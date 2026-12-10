using Microsoft.Data.SqlClient;
using System.Text;

namespace SmartCommunity.Tests
{
    // 帳單服務測試（第 4 階段模組四）：直接呼叫 BillService，搭配可以指定「今天」的時鐘。
    // 驗證交接包的三條完成標準：
    //   1. 批次產生 2027-01 管理費時，每個啟用中的戶別都產生一筆；同一帳期、同一類型重複產生不會出現第二筆。
    //   2. 金額只接受大於 0、最多兩位小數，錯誤訊息為中文。
    //   3. 繳費期限已過、仍未繳的帳單標示為逾期。
    // 另外驗證：並行批次產生與並行標記已繳、住戶只看到自己這一戶、刪除規則、篩選、CSV、操作紀錄。
    // HTTP 權限與頁面在 BillApiTests。
    //
    // 每個測試開始前清掉所有帳單與戶別（只在 _tests 資料庫執行），建立 A 棟 5F-2（兩位成員）、B 棟 3F-1（一位成員）、
    // 已停用的 C 棟 2F-1，以及一位沒有綁定戶別的住戶。
    [Collection("Database")]
    public class BillServiceTests : IDisposable
    {
        private const string Prefix = "bil_test_";

        // 「今天」固定在 2026-12-10 10:00（台灣時間）。
        private static readonly DateTime Today = new(2026, 12, 10, 10, 0, 0);

        private readonly int _adminId = 930000 + Random.Shared.Next(0, 9999);
        private readonly CurrentUser _admin;
        private readonly AdjustableTimeProvider _time = new(Today);
        private readonly int _householdA;
        private readonly int _householdB;
        private readonly int _inactiveHousehold;
        private readonly CurrentUser _memberA1;
        private readonly CurrentUser _memberA2;
        private readonly CurrentUser _memberB;
        private readonly CurrentUser _unassigned;

        // 可以撥動的假時鐘：TaiwanClock 以 UTC 計算，所以存「台灣時間 - 8 小時」。
        private sealed class AdjustableTimeProvider(DateTime taiwanNow) : TimeProvider
        {
            public DateTime TaiwanNow { get; set; } = taiwanNow;
            public override DateTimeOffset GetUtcNow() => new(TaiwanNow.AddHours(-8), TimeSpan.Zero);
        }

        public BillServiceTests()
        {
            _admin = new CurrentUser { UserId = _adminId, UserName = "bil_admin", Role = "manager" };
            Execute(@"
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;
                DELETE FROM member WHERE userName LIKE 'bil[_]test[_]%';");
            foreach (var name in new[] { "a1", "a2", "b", "n" })
            {
                Execute($@"INSERT INTO member(userName, password, age, email, phone, role, isActive)
                           VALUES(N'{Prefix}{name}', N'x', 30, N'{Prefix}{name}@example.invalid', N'0900000000', N'user', 1);");
            }

            var households = CreateHouseholdService();
            _householdA = households.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin).Id;
            _householdB = households.CreateHousehold(new HouseholdInput { Building = "B", Floor = "3", Unit = "1" }, _admin).Id;
            _inactiveHousehold = households.CreateHousehold(new HouseholdInput { Building = "C", Floor = "2", Unit = "1" }, _admin).Id;
            Execute($"UPDATE Households SET IsActive = 0 WHERE Id = {_inactiveHousehold};");
            households.AddMember(_householdA, new AddHouseholdMemberInput { UserName = Prefix + "a1" }, _admin);
            households.AddMember(_householdA, new AddHouseholdMemberInput { UserName = Prefix + "a2" }, _admin);
            households.AddMember(_householdB, new AddHouseholdMemberInput { UserName = Prefix + "b" }, _admin);

            _memberA1 = Resident("a1");
            _memberA2 = Resident("a2");
            _memberB = Resident("b");
            _unassigned = Resident("n");
        }

        public void Dispose()
        {
            Execute($"DELETE FROM AdminActionLogs WHERE AdminUserId = {_adminId};");
        }

        // ── 完成標準 1：批次產生 ──

        [Fact]
        public void 批次產生2027_01管理費_每個啟用中戶別一筆_重複產生不會出現第二筆()
        {
            var service = CreateService();
            var first = service.CreateManagementFees(Batch("2027-01", 1500m), _admin);
            Assert.Equal("2027-01", first.Period);
            Assert.Equal(2, first.CreatedCount);
            Assert.Equal(0, first.SkippedCount);

            var bills = service.GetBills(new BillFilter { Period = "2027-01" }).Items;
            Assert.Equal(new[] { _householdA, _householdB }, bills.Select(b => b.HouseholdId).OrderBy(id => id));
            Assert.All(bills, b =>
            {
                Assert.Equal(BillTypes.ManagementFee, b.BillType);
                Assert.Equal(1500m, b.Amount);
                Assert.Equal(new DateTime(2027, 1, 15), b.DueDate);
                Assert.Equal("未繳", b.StatusText);
            });
            Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM Bills WHERE HouseholdId = {_inactiveHousehold}"));

            var second = service.CreateManagementFees(Batch("2027-01", 1800m), _admin);
            Assert.Equal(0, second.CreatedCount);
            Assert.Equal(2, second.SkippedCount);
            Assert.Equal(2, Scalar("SELECT COUNT(*) FROM Bills WHERE Period = '2027-01'"));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Bills WHERE Amount = 1800"));

            // 之後新增的戶：再產生一次只補這一戶。
            var newHousehold = CreateHouseholdService().CreateHousehold(new HouseholdInput { Building = "D", Floor = "1", Unit = "1" }, _admin).Id;
            var third = service.CreateManagementFees(Batch("2027/1", 1500m), _admin);
            Assert.Equal(1, third.CreatedCount);
            Assert.Equal(2, third.SkippedCount);
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM Bills WHERE HouseholdId = {newHousehold} AND Period = '2027-01'"));
        }

        [Fact]
        public void 已經單筆開過管理費的戶_批次產生時略過_單筆重複新增回中文訊息()
        {
            var service = CreateService();
            service.CreateBill(Single(_householdA, "2027-01", BillTypes.ManagementFee, 1500m), _admin);
            // 同一期的水費是不同類型，可以另外開。
            service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, 320.5m), _admin);

            Assert.Equal("A 棟 5F-2 2027-01 的管理費已經有帳單了，不能重複新增。", Assert.Throws<BusinessRuleException>(() =>
                service.CreateBill(Single(_householdA, "2027-1", BillTypes.ManagementFee, 999m), _admin)).Message);

            var batch = service.CreateManagementFees(Batch("2027-01", 1500m), _admin);
            Assert.Equal(1, batch.CreatedCount);
            Assert.Equal(1, batch.SkippedCount);
            Assert.Equal(3, Scalar("SELECT COUNT(*) FROM Bills"));
        }

        [Fact]
        public async Task 兩位管理員同時批次產生同一期_每戶仍然只有一筆()
        {
            for (var round = 0; round < 30; round++)
            {
                var period = new DateTime(2027, 1, 1).AddMonths(round).ToString("yyyy-MM");
                var results = await TestDatabase.RunConcurrently(2, _ => CreateService().CreateManagementFees(Batch(period, 1500m), _admin));

                Assert.Equal(2, results.Sum(r => r.CreatedCount));
                Assert.Equal(2, results.Sum(r => r.SkippedCount));
                Assert.Equal(2, Scalar($"SELECT COUNT(*) FROM Bills WHERE Period = '{period}'"));
            }
        }

        [Fact]
        public async Task 單筆新增與批次產生同時進行_不會出現重複也不會出錯()
        {
            for (var round = 0; round < 30; round++)
            {
                var period = new DateTime(2028, 1, 1).AddMonths(round).ToString("yyyy-MM");
                var results = await TestDatabase.RunConcurrently(2, index =>
                {
                    try
                    {
                        if (index == 0)
                        {
                            CreateService().CreateBill(Single(_householdA, period, BillTypes.ManagementFee, 1500m), _admin);
                        }
                        else
                        {
                            CreateService().CreateManagementFees(Batch(period, 1500m), _admin);
                        }
                        return "ok";
                    }
                    catch (BusinessRuleException ex)
                    {
                        return ex.Message;
                    }
                });

                // 單筆先完成時批次略過 A 戶；批次先完成時單筆回中文的「已經有帳單」。兩種都只會有一筆。
                Assert.All(results, r => Assert.True(r == "ok" || r.EndsWith("不能重複新增。"), r));
                Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM Bills WHERE Period = '{period}' AND HouseholdId = {_householdA}"));
                Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM Bills WHERE Period = '{period}' AND HouseholdId = {_householdB}"));
            }
        }

        // ── 完成標準 2：金額 ──

        [Fact]
        public void 金額只接受大於0且最多兩位小數_錯誤訊息是中文()
        {
            var service = CreateService();
            string SingleError(decimal? amount) => Assert.Throws<BusinessRuleException>(() =>
                service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, amount), _admin)).Message;
            string BatchError(decimal? amount) => Assert.Throws<BusinessRuleException>(() =>
                service.CreateManagementFees(Batch("2027-01", amount), _admin)).Message;

            foreach (var error in new Func<decimal?, string>[] { SingleError, BatchError })
            {
                Assert.Equal("請填寫金額。", error(null));
                Assert.Equal("金額必須大於 0。", error(0m));
                Assert.Equal("金額必須大於 0。", error(-100m));
                Assert.Equal("金額最多到小數點後兩位。", error(100.123m));
                Assert.Equal("金額最多到小數點後兩位。", error(0.001m));
                Assert.Equal("金額不能超過 1,000,000 元。", error(1_000_000.01m));
            }

            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Bills"));

            Assert.Equal(0.01m, service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, 0.01m), _admin).Amount);
            Assert.Equal(320.5m, service.CreateBill(Single(_householdA, "2027-01", BillTypes.Electricity, 320.50m), _admin).Amount);
            Assert.Equal(1_000_000m, service.CreateBill(Single(_householdA, "2027-01", BillTypes.ManagementFee, 1_000_000m), _admin).Amount);
        }

        [Fact]
        public void 其他欄位的驗證訊息_都是中文()
        {
            var service = CreateService();
            string Error(BillInput? input) => Assert.Throws<BusinessRuleException>(() => service.CreateBill(input, _admin)).Message;

            Assert.Equal("請選擇帳單的戶別。", Error(null));
            Assert.Equal("這一戶不存在或已停用，請重新選擇戶別。", Error(Single(999999, "2027-01", 1, 100m)));
            Assert.Equal("這一戶不存在或已停用，請重新選擇戶別。", Error(Single(_inactiveHousehold, "2027-01", 1, 100m)));
            Assert.Equal("請填寫帳期，例如「2027-01」。", Error(Single(_householdA, " ", 1, 100m)));
            Assert.Equal("帳期格式不正確，請用「2027-01」這樣的年-月格式。", Error(Single(_householdA, "2027-13", 1, 100m)));
            Assert.Equal("帳期格式不正確，請用「2027-01」這樣的年-月格式。", Error(Single(_householdA, "一月", 1, 100m)));
            Assert.Equal("帳期不正確，請重新選擇。", Error(Single(_householdA, "1999-12", 1, 100m)));
            Assert.Equal("請選擇帳單類型。", Error(Single(_householdA, "2027-01", null, 100m)));
            Assert.Equal("帳單類型不正確，請重新選擇。", Error(Single(_householdA, "2027-01", 9, 100m)));
            Assert.Equal("請填寫繳費期限。", Error(new BillInput { HouseholdId = _householdA, Period = "2027-01", BillType = 1, Amount = 100m }));
            Assert.Equal("繳費期限不正確，請重新選擇。", Error(Single(_householdA, "2027-01", 1, 100m, dueDate: new DateTime(1999, 1, 1))));
            Assert.Equal("請填寫帳期，例如「2027-01」。", Assert.Throws<BusinessRuleException>(() => service.CreateManagementFees(null, _admin)).Message);

            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Bills"));
        }

        [Fact]
        public void 沒有啟用中戶別時_批次產生回中文訊息()
        {
            Execute("UPDATE member SET HouseholdId = NULL WHERE HouseholdId IS NOT NULL; UPDATE Households SET IsActive = 0;");
            Assert.Equal("目前沒有啟用中的戶別，請先到「住戶管理」建立戶別。", Assert.Throws<BusinessRuleException>(() =>
                CreateService().CreateManagementFees(Batch("2027-01", 1500m), _admin)).Message);
        }

        // ── 完成標準 3：逾期 ──

        [Fact]
        public void 過了繳費期限仍未繳_標示為逾期_期限當天與已繳都不算()
        {
            var service = CreateService();
            var yesterday = service.CreateBill(Single(_householdA, "2026-11", BillTypes.ManagementFee, 1500m, dueDate: Today.AddDays(-1)), _admin);
            var dueToday = service.CreateBill(Single(_householdA, "2026-11", BillTypes.Water, 300m, dueDate: Today.Date), _admin);
            var paidLate = service.CreateBill(Single(_householdA, "2026-10", BillTypes.ManagementFee, 1500m, dueDate: Today.AddDays(-30)), _admin);
            service.MarkPaid(paidLate.Id, new BillPaymentInput { PaymentMethod = PaymentMethods.Cash }, _admin);

            Assert.True(service.GetBill(yesterday.Id).IsOverdue);
            Assert.Equal("逾期", service.GetBill(yesterday.Id).StatusText);
            Assert.False(service.GetBill(dueToday.Id).IsOverdue);
            Assert.Equal("未繳", service.GetBill(dueToday.Id).StatusText);
            Assert.False(service.GetBill(paidLate.Id).IsOverdue);
            Assert.Equal("已繳", service.GetBill(paidLate.Id).StatusText);

            var mine = service.GetMyBills(_memberA1);
            Assert.Equal(2, mine.UnpaidCount);
            Assert.Equal(1, mine.OverdueCount);
            Assert.Equal(1800m, mine.UnpaidTotal);
            Assert.Equal("NT$ 1,800", mine.UnpaidTotalText);
            Assert.Equal(new[] { yesterday.Id }, mine.Bills.Items.Where(b => b.IsOverdue).Select(b => b.Id));
            Assert.Equal(new[] { yesterday.Id }, service.GetBills(new BillFilter { Status = BillDisplayStatuses.Overdue }).Items.Select(b => b.Id));

            // 過了一天，原本「今天到期」的也變成逾期。
            _time.TaiwanNow = Today.AddDays(1);
            Assert.True(service.GetBill(dueToday.Id).IsOverdue);
            Assert.Equal(2, service.GetMyBills(_memberA2).OverdueCount);
        }

        // ── 住戶端 ──

        [Fact]
        public void 同戶兩位成員看到同一份帳單與未繳總額_其他戶與未綁定看不到()
        {
            var service = CreateService();
            service.CreateManagementFees(Batch("2027-01", 1500m), _admin);
            service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, 320.5m), _admin);

            foreach (var member in new[] { _memberA1, _memberA2 })
            {
                var mine = service.GetMyBills(member);
                Assert.True(mine.HasHousehold);
                Assert.Equal("A 棟 5F-2", mine.HouseholdLabel);
                Assert.Equal(2, mine.UnpaidCount);
                Assert.Equal(1820.5m, mine.UnpaidTotal);
                Assert.Equal("NT$ 1,820.50", mine.UnpaidTotalText);
                Assert.All(mine.Bills.Items, b => Assert.Equal(_householdA, b.HouseholdId));
                Assert.Equal(2, service.GetUnpaidCount(member));
            }

            var other = service.GetMyBills(_memberB);
            Assert.Equal(1, other.UnpaidCount);
            Assert.Equal(1500m, other.UnpaidTotal);
            Assert.All(other.Bills.Items, b => Assert.Equal(_householdB, b.HouseholdId));

            var none = service.GetMyBills(_unassigned);
            Assert.False(none.HasHousehold);
            Assert.Empty(none.Bills.Items);
            Assert.Equal(0, service.GetUnpaidCount(_unassigned));
            Assert.Equal(0, service.GetUnpaidCount(new CurrentUser()));
        }

        // ── 標記已繳與刪除 ──

        [Fact]
        public void 標記已繳_記錄方式與日期_已繳不能再繳()
        {
            var service = CreateService();
            var bill = service.CreateBill(Single(_householdA, "2026-12", BillTypes.ManagementFee, 1500m), _admin);

            Assert.Equal("請選擇繳費方式。", Assert.Throws<BusinessRuleException>(() => service.MarkPaid(bill.Id, null, _admin)).Message);
            Assert.Equal("請選擇繳費方式。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPaid(bill.Id, new BillPaymentInput { PaymentMethod = 9 }, _admin)).Message);
            Assert.Equal("繳費日期不能晚於今天。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPaid(bill.Id, new BillPaymentInput { PaymentMethod = 1, PaidDate = Today.AddDays(1) }, _admin)).Message);
            Assert.Equal("繳費日期不正確，請重新選擇。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPaid(bill.Id, new BillPaymentInput { PaymentMethod = 1, PaidDate = new DateTime(1999, 1, 1) }, _admin)).Message);
            Assert.Equal("找不到這筆帳單，請重新整理頁面。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPaid(999999, new BillPaymentInput { PaymentMethod = 1 }, _admin)).Message);

            var paid = service.MarkPaid(bill.Id, new BillPaymentInput { PaymentMethod = PaymentMethods.Transfer }, _admin);
            Assert.Equal(BillStatuses.Paid, paid.Status);
            Assert.Equal("轉帳", paid.PaymentMethodText);
            Assert.Equal(Today.Date, paid.PaidDate);
            Assert.Equal(0, service.GetUnpaidCount(_memberA1));

            Assert.Equal("這筆帳單已經繳過了。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPaid(bill.Id, new BillPaymentInput { PaymentMethod = PaymentMethods.Cash }, _admin)).Message);
            Assert.Equal("轉帳", service.GetBill(bill.Id).PaymentMethodText);
        }

        [Fact]
        public async Task 兩位管理員同時標記已繳_只有一次成功()
        {
            for (var round = 0; round < 20; round++)
            {
                var period = new DateTime(2027, 1, 1).AddMonths(round).ToString("yyyy-MM");
                var billId = CreateService().CreateBill(Single(_householdA, period, BillTypes.ManagementFee, 1500m), _admin).Id;
                var results = await TestDatabase.RunConcurrently(2, index =>
                {
                    try
                    {
                        CreateService().MarkPaid(billId, new BillPaymentInput { PaymentMethod = index + 1 }, _admin);
                        return (Success: true, Message: PaymentMethods.GetText(index + 1));
                    }
                    catch (BusinessRuleException ex)
                    {
                        return (Success: false, ex.Message);
                    }
                });

                var winner = Assert.Single(results, r => r.Success);
                Assert.Equal("這筆帳單已經繳過了。", Assert.Single(results, r => !r.Success).Message);
                Assert.Equal(winner.Message, CreateService().GetBill(billId).PaymentMethodText);
            }

            Assert.Equal(20, Scalar($"SELECT COUNT(*) FROM AdminActionLogs WHERE AdminUserId = {_adminId} AND ActionType = {BillAuditCodes.MarkPaid}"));
        }

        [Fact]
        public void 刪除帳單_只能刪未繳的()
        {
            var service = CreateService();
            var unpaid = service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, 300m), _admin);
            var paid = service.CreateBill(Single(_householdA, "2027-01", BillTypes.Electricity, 500m), _admin);
            service.MarkPaid(paid.Id, new BillPaymentInput { PaymentMethod = PaymentMethods.Cash }, _admin);

            service.DeleteBill(unpaid.Id, _admin);
            Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM Bills WHERE Id = {unpaid.Id}"));
            Assert.Equal("找不到這筆帳單，請重新整理頁面。", Assert.Throws<BusinessRuleException>(() => service.DeleteBill(unpaid.Id, _admin)).Message);
            Assert.Equal("已繳的帳單不能刪除。", Assert.Throws<BusinessRuleException>(() => service.DeleteBill(paid.Id, _admin)).Message);
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM Bills WHERE Id = {paid.Id}"));

            // 刪掉開錯的那筆之後，可以重新開同一期同類型的帳單。
            Assert.Equal(320m, service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, 320m), _admin).Amount);
        }

        // ── 後台篩選與匯出 ──

        [Fact]
        public void 後台篩選_依帳期類型狀態與戶別()
        {
            var service = CreateService();
            service.CreateManagementFees(Batch("2027-01", 1500m), _admin);
            service.CreateManagementFees(Batch("2027-02", 1500m), _admin);
            var water = service.CreateBill(Single(_householdB, "2027-01", BillTypes.Water, 300m), _admin);
            service.MarkPaid(water.Id, new BillPaymentInput { PaymentMethod = PaymentMethods.Cash }, _admin);

            int Count(BillFilter filter) => service.GetBills(filter).TotalCount;
            Assert.Equal(3, Count(new BillFilter { Period = "2027-01" }));
            Assert.Equal(3, Count(new BillFilter { Period = "2027/1" }));
            Assert.Equal(4, Count(new BillFilter { BillType = BillTypes.ManagementFee }));
            Assert.Equal(1, Count(new BillFilter { Status = BillDisplayStatuses.Paid }));
            Assert.Equal(4, Count(new BillFilter { Status = BillDisplayStatuses.Unpaid }));
            Assert.Equal(3, Count(new BillFilter { HouseholdId = _householdB }));
            Assert.Equal(1, Count(new BillFilter { HouseholdId = _householdB, Period = "2027-01", BillType = BillTypes.Water }));
            // 打錯的條件當成「全部」，不讓整頁出錯。
            Assert.Equal(5, Count(new BillFilter { Period = "abc", BillType = 99, Status = "x", Page = -1, PageSize = 0 }));
            // 新的帳期排前面，並填好戶別名稱。
            var items = service.GetBills(null).Items;
            Assert.Equal("2027-02", items[0].Period);
            Assert.All(items, i => Assert.False(string.IsNullOrEmpty(i.HouseholdLabel)));
        }

        [Fact]
        public void 匯出CSV_有BOM與中文標題_套用篩選()
        {
            var service = CreateService();
            service.CreateManagementFees(Batch("2027-01", 1500m), _admin);
            var water = service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, 320.5m, dueDate: Today.AddDays(-1)), _admin);

            var bytes = service.ExportCsv(new BillFilter { HouseholdId = _householdA, BillType = BillTypes.Water });
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
            var lines = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
            Assert.Equal("編號,戶別,帳期,類型,金額,繳費期限,狀態,繳費方式,繳費日期", lines[0]);
            Assert.Equal($"\"{water.Id}\",\"A 棟 5F-2\",\"2027-01\",\"水費\",\"320.5\",\"2026-12-09\",\"逾期\",\"\",\"\"", Assert.Single(lines.Skip(1)));

            Assert.Equal(4, Encoding.UTF8.GetString(service.ExportCsv(null)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        }

        [Fact]
        public void 匯出超過上限_回中文訊息_不默默截斷()
        {
            // 用不同帳期與類型產生 5001 筆（同一戶同一期同類型只能一筆）。
            Execute($@"
                INSERT INTO Bills(HouseholdId, Period, BillType, Amount, DueDate, Status, CreatedBy, CreatedAt)
                SELECT {_householdA}, FORMAT(DATEADD(MONTH, n / 3, '2000-01-01'), 'yyyy-MM'), n % 3 + 1, 100, '2026-12-31', 1, 0, GETDATE()
                FROM (SELECT TOP ({BillRepository.ExportLimit + 1}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
                      FROM sys.all_objects a CROSS JOIN sys.all_objects b) numbers;");
            var service = CreateService();

            Assert.Equal($"符合條件的帳單有 {BillRepository.ExportLimit + 1} 筆，超過一次匯出的上限 {BillRepository.ExportLimit} 筆，請先選擇帳期再匯出。",
                Assert.Throws<BusinessRuleException>(() => service.ExportCsv(null)).Message);
            Assert.NotEmpty(service.ExportCsv(new BillFilter { Period = "2000-01" }));
        }

        [Fact]
        public void 新增批次已繳刪除_都寫入管理者操作紀錄_名稱是中文()
        {
            var service = CreateService();
            var bill = service.CreateBill(Single(_householdA, "2027-01", BillTypes.Water, 320.5m), _admin);
            service.CreateManagementFees(Batch("2027-01", 1500m), _admin);
            service.MarkPaid(bill.Id, new BillPaymentInput { PaymentMethod = PaymentMethods.Cash, PaidDate = new DateTime(2026, 12, 9) }, _admin);
            var wrong = service.CreateBill(Single(_householdB, "2027-01", BillTypes.Electricity, 999m), _admin);
            service.DeleteBill(wrong.Id, _admin);

            var logs = new AdminActionLogService(new AdminActionLogRepository(new DBmanager(TestDatabase.ConnectionString)))
                .GetLogs(new AdminActionLogFilter { AdminKeyword = _adminId.ToString(), PageSize = 50 }).Items
                .Where(l => l.ActionType is >= 400 and < 500)
                .OrderBy(l => l.Id)
                .ToList();

            Assert.Equal(new[] { "新增帳單", "批次產生帳單", "帳單標記已繳", "新增帳單", "刪除帳單" }, logs.Select(l => l.ActionTypeText));
            Assert.All(logs, l => Assert.Equal("帳單", l.TargetTypeText));
            Assert.Equal("新增 A 棟 5F-2 2027-01 水費 NT$ 320.50", logs[0].Reason);
            Assert.Equal("批次產生 2027-01 管理費（每戶 NT$ 1,500）：新增 2 戶，略過 0 戶", logs[1].Reason);
            Assert.Equal("A 棟 5F-2 2027-01 水費 已繳（現金，2026-12-09）", logs[2].Reason);
            Assert.Equal("刪除 B 棟 3F-1 2027-01 電費 NT$ 999", logs[4].Reason);
        }

        private static BillInput Single(int householdId, string period, int? billType, decimal? amount, DateTime? dueDate = null) => new()
        {
            HouseholdId = householdId,
            Period = period,
            BillType = billType,
            Amount = amount,
            DueDate = dueDate ?? new DateTime(2027, 1, 15)
        };

        private static BillBatchInput Batch(string period, decimal? amount) => new()
        {
            Period = period,
            Amount = amount,
            DueDate = new DateTime(2027, 1, 15)
        };

        private BillService CreateService()
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            return new BillService(
                new BillRepository(dbManager),
                CreateHouseholdService(),
                new AdminActionLogService(new AdminActionLogRepository(dbManager)),
                new TaiwanClock(_time));
        }

        private static HouseholdService CreateHouseholdService()
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            return new HouseholdService(new HouseholdRepository(dbManager), new AdminActionLogService(new AdminActionLogRepository(dbManager)));
        }

        private static CurrentUser Resident(string name) => new()
        {
            UserId = Scalar($"SELECT id FROM member WHERE userName = N'{Prefix}{name}'"),
            UserName = Prefix + name,
            Role = "user"
        };

        private static void Execute(string sql)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.ExecuteNonQuery();
        }

        private static int Scalar(string sql)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }
}
