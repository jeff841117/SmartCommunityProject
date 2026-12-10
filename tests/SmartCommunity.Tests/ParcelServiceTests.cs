using Microsoft.Data.SqlClient;
using System.Text;

namespace SmartCommunity.Tests
{
    // 快遞服務測試（第 4 階段模組三）：直接呼叫 ParcelService，搭配可以指定「現在幾點」的時鐘。
    // 驗證交接包的三條完成標準：
    //   1. 登記 A 棟 5F-2 的快遞後，該戶兩位成員都看到「待領取 1 件」，其他戶看不到。
    //   2. 已領取的快遞不能再改成退回（中文錯誤）。
    //   3. 兩位管理員同時標記已領取，只有一次成功。
    // 另外驗證：驗證訊息、收件時間換算、篩選、CSV 匯出、操作紀錄。HTTP 權限與 API 格式在 ParcelApiTests。
    //
    // 每個測試開始前清掉所有快遞與戶別（只在 _tests 資料庫執行），建立 A 棟 5F-2（兩位成員）與 B 棟 3F-1（一位成員），
    // 另有一位沒有綁定戶別的住戶。
    [Collection("Database")]
    public class ParcelServiceTests : IDisposable
    {
        private const string Prefix = "pcl_test_";

        // 「現在」固定在 2026-12-10 10:00（台灣時間）。
        private static readonly DateTime Today = new(2026, 12, 10, 10, 0, 0);

        private readonly int _adminId = 920000 + Random.Shared.Next(0, 9999);
        private readonly CurrentUser _admin;
        private readonly AdjustableTimeProvider _time = new(Today);
        private readonly int _householdA;
        private readonly int _householdB;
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

        public ParcelServiceTests()
        {
            _admin = new CurrentUser { UserId = _adminId, UserName = "pcl_admin", Role = "manager" };
            Execute(@"
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;
                DELETE FROM member WHERE userName LIKE 'pcl[_]test[_]%';");
            foreach (var name in new[] { "a1", "a2", "b", "n" })
            {
                Execute($@"INSERT INTO member(userName, password, age, email, phone, role, isActive)
                           VALUES(N'{Prefix}{name}', N'x', 30, N'{Prefix}{name}@example.invalid', N'0900000000', N'user', 1);");
            }

            var households = CreateHouseholdService();
            _householdA = households.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin).Id;
            _householdB = households.CreateHousehold(new HouseholdInput { Building = "B", Floor = "3", Unit = "1" }, _admin).Id;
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

        // ── 完成標準 1 ──

        [Fact]
        public void 登記A棟5F2的快遞_同戶兩位成員都看到待領取1件_其他戶看不到()
        {
            var service = CreateService();
            var created = service.RegisterParcel(Input(_householdA), _admin);
            Assert.Equal("A 棟 5F-2", created.HouseholdLabel);
            Assert.Equal(ParcelStatuses.Pending, created.Status);

            foreach (var member in new[] { _memberA1, _memberA2 })
            {
                var mine = service.GetMyParcels(member);
                Assert.True(mine.HasHousehold);
                Assert.Equal("A 棟 5F-2", mine.HouseholdLabel);
                Assert.Equal(1, mine.PendingCount);
                Assert.Equal(1, service.GetPendingCount(member));
                Assert.Equal(created.Id, Assert.Single(mine.Parcels.Items).Id);
            }

            var other = service.GetMyParcels(_memberB);
            Assert.Equal(0, other.PendingCount);
            Assert.Empty(other.Parcels.Items);
            Assert.Equal(0, service.GetPendingCount(_memberB));

            var none = service.GetMyParcels(_unassigned);
            Assert.False(none.HasHousehold);
            Assert.Empty(none.Parcels.Items);
            Assert.Equal(0, service.GetPendingCount(_unassigned));
            Assert.Equal(0, service.GetPendingCount(new CurrentUser()));
        }

        [Fact]
        public void 領取後_待領取件數歸零_紀錄仍在我的快遞裡()
        {
            var service = CreateService();
            var created = service.RegisterParcel(Input(_householdA), _admin);
            service.MarkPickedUp(created.Id, new ParcelPickupInput { PickedUpBy = "  本人  " }, _admin);

            var mine = service.GetMyParcels(_memberA2);
            Assert.Equal(0, mine.PendingCount);
            var item = Assert.Single(mine.Parcels.Items);
            Assert.Equal(ParcelStatuses.PickedUp, item.Status);
            Assert.Equal("本人", item.PickedUpBy);
            Assert.Equal(Today, item.PickedUpAt);
        }

        [Fact]
        public void 我的快遞_待領取排在前面_其餘依收件時間新到舊()
        {
            var service = CreateService();
            var oldPending = service.RegisterParcel(Input(_householdA, description: "舊的待領取", receivedAt: Today.AddDays(-3)), _admin);
            var newPickedUp = service.RegisterParcel(Input(_householdA, description: "新的已領取", receivedAt: Today.AddHours(-1)), _admin);
            var newestPending = service.RegisterParcel(Input(_householdA, description: "最新的待領取", receivedAt: Today.AddMinutes(-10)), _admin);
            service.MarkPickedUp(newPickedUp.Id, new ParcelPickupInput { PickedUpBy = "本人" }, _admin);

            Assert.Equal(new[] { newestPending.Id, oldPending.Id, newPickedUp.Id }, service.GetMyParcels(_memberA1).Parcels.Items.Select(i => i.Id));
            Assert.Equal(new[] { newestPending.Id, oldPending.Id, newPickedUp.Id }, service.GetParcels(null).Items.Select(i => i.Id));
        }

        // ── 完成標準 2 ──

        [Fact]
        public void 已領取的快遞_不能再改成退回_也不能再領一次()
        {
            var service = CreateService();
            var created = service.RegisterParcel(Input(_householdA), _admin);
            service.MarkPickedUp(created.Id, new ParcelPickupInput { PickedUpBy = "本人" }, _admin);

            Assert.Equal("這件快遞已經領取，不能再改成退回。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkReturned(created.Id, new ParcelReturnInput { Reason = "超過期限" }, _admin)).Message);
            Assert.Equal("這件快遞已經領取了。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPickedUp(created.Id, new ParcelPickupInput { PickedUpBy = "代領：王小明" }, _admin)).Message);

            var stored = service.GetParcel(created.Id);
            Assert.Equal(ParcelStatuses.PickedUp, stored.Status);
            Assert.Equal("本人", stored.PickedUpBy);
            Assert.Null(stored.ReturnReason);
        }

        [Fact]
        public void 已退回的快遞_不能再標記領取_也不能再退回一次()
        {
            var service = CreateService();
            var created = service.RegisterParcel(Input(_householdA), _admin);
            var returned = service.MarkReturned(created.Id, new ParcelReturnInput { Reason = "超過保管期限" }, _admin);
            Assert.Equal(ParcelStatuses.Returned, returned.Status);
            Assert.Equal("超過保管期限", returned.ReturnReason);
            Assert.Equal(0, service.GetPendingCount(_memberA1));

            Assert.Equal("這件快遞已經退回，不能再標記為已領取。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPickedUp(created.Id, new ParcelPickupInput { PickedUpBy = "本人" }, _admin)).Message);
            Assert.Equal("這件快遞已經退回了。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkReturned(created.Id, new ParcelReturnInput { Reason = "再退一次" }, _admin)).Message);
            Assert.Equal("超過保管期限", service.GetParcel(created.Id).ReturnReason);
        }

        [Fact]
        public void 找不到的快遞_回傳中文訊息()
        {
            var service = CreateService();
            Assert.Equal("找不到這件快遞，請重新整理頁面。", Assert.Throws<BusinessRuleException>(() => service.GetParcel(999999)).Message);
            Assert.Equal("找不到這件快遞，請重新整理頁面。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPickedUp(999999, new ParcelPickupInput { PickedUpBy = "本人" }, _admin)).Message);
            Assert.Equal("找不到這件快遞，請重新整理頁面。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkReturned(999999, new ParcelReturnInput { Reason = "x" }, _admin)).Message);
        }

        // ── 完成標準 3 ──

        [Fact]
        public async Task 兩位管理員同時標記已領取_只有一次成功()
        {
            // 重複多輪：同時開始的兩個請求，每一輪都只能有一個更新到資料，另一個拿到中文錯誤。
            for (var round = 0; round < 20; round++)
            {
                var parcelId = CreateService().RegisterParcel(Input(_householdA, description: $"第 {round} 輪"), _admin).Id;
                var results = await TestDatabase.RunConcurrently(2, index =>
                {
                    try
                    {
                        CreateService().MarkPickedUp(parcelId, new ParcelPickupInput { PickedUpBy = $"管理員{index}" }, _admin);
                        return (Success: true, Message: $"管理員{index}");
                    }
                    catch (BusinessRuleException ex)
                    {
                        return (Success: false, ex.Message);
                    }
                });

                var winner = Assert.Single(results, r => r.Success);
                Assert.Equal("這件快遞已經領取了。", Assert.Single(results, r => !r.Success).Message);
                Assert.Equal(winner.Message, CreateService().GetParcel(parcelId).PickedUpBy);
            }

            Assert.Equal(20, Scalar($"SELECT COUNT(*) FROM AdminActionLogs WHERE AdminUserId = {_adminId} AND ActionType = {ParcelAuditCodes.MarkPickedUp}"));
        }

        [Fact]
        public async Task 一位標記領取同時另一位標記退回_只有一個成功()
        {
            for (var round = 0; round < 20; round++)
            {
                var parcelId = CreateService().RegisterParcel(Input(_householdA, description: $"第 {round} 輪"), _admin).Id;
                var results = await TestDatabase.RunConcurrently(2, index =>
                {
                    try
                    {
                        var service = CreateService();
                        if (index == 0)
                        {
                            service.MarkPickedUp(parcelId, new ParcelPickupInput { PickedUpBy = "本人" }, _admin);
                        }
                        else
                        {
                            service.MarkReturned(parcelId, new ParcelReturnInput { Reason = "退回" }, _admin);
                        }
                        return true;
                    }
                    catch (BusinessRuleException)
                    {
                        return false;
                    }
                });

                Assert.Single(results, r => r);
                var stored = CreateService().GetParcel(parcelId);
                Assert.True(stored.Status == ParcelStatuses.PickedUp ? stored.ReturnReason is null : stored.PickedUpBy is null);
            }
        }

        // ── 驗證與時間 ──

        [Fact]
        public void 登記時的驗證訊息_都是中文()
        {
            var service = CreateService();
            string Error(ParcelInput? input) => Assert.Throws<BusinessRuleException>(() => service.RegisterParcel(input, _admin)).Message;

            Assert.Equal("請選擇收件的戶別。", Error(null));
            Assert.Equal("請選擇收件的戶別。", Error(new ParcelInput { Carrier = "黑貓", Description = "紙箱" }));
            Assert.Equal("這一戶不存在或已停用，請重新選擇戶別。", Error(Input(999999)));
            Assert.Equal("請填寫物流業者。", Error(Input(_householdA, carrier: "   ")));
            Assert.Equal("物流業者最多 30 個字。", Error(Input(_householdA, carrier: new string('黑', 31))));
            Assert.Equal("請填寫品項描述，例如「紙箱一件」。", Error(Input(_householdA, description: "")));
            Assert.Equal("品項描述最多 100 個字。", Error(Input(_householdA, description: new string('箱', 101))));
            Assert.Equal("追蹤號碼最多 50 個字。", Error(Input(_householdA, trackingNumber: new string('1', 51))));
            Assert.Equal("收件時間不能晚於現在。", Error(Input(_householdA, receivedAt: Today.AddHours(1))));
            Assert.Equal("收件時間不正確，請重新選擇。", Error(Input(_householdA, receivedAt: new DateTime(1999, 12, 31))));

            Assert.Equal("請填寫領取人，例如「本人」或代領人的名字。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPickedUp(1, null, _admin)).Message);
            Assert.Equal("領取人最多 30 個字。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkPickedUp(1, new ParcelPickupInput { PickedUpBy = new string('王', 31) }, _admin)).Message);
            Assert.Equal("請填寫退回原因。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkReturned(1, new ParcelReturnInput { Reason = " " }, _admin)).Message);
            Assert.Equal("退回原因最多 200 個字。", Assert.Throws<BusinessRuleException>(() =>
                service.MarkReturned(1, new ParcelReturnInput { Reason = new string('退', 201) }, _admin)).Message);

            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Parcels"));
        }

        [Fact]
        public void 停用的戶_不能登記_但舊紀錄仍顯示戶別名稱()
        {
            var service = CreateService();
            var created = service.RegisterParcel(Input(_householdB), _admin);
            Execute($"UPDATE member SET HouseholdId = NULL WHERE HouseholdId = {_householdB}; UPDATE Households SET IsActive = 0 WHERE Id = {_householdB};");

            Assert.Equal("這一戶不存在或已停用，請重新選擇戶別。", Assert.Throws<BusinessRuleException>(() =>
                service.RegisterParcel(Input(_householdB), _admin)).Message);
            Assert.DoesNotContain(service.GetHouseholdOptions(), h => h.Id == _householdB);
            Assert.Equal("B 棟 3F-1", service.GetParcel(created.Id).HouseholdLabel);
        }

        [Fact]
        public void 收件時間_留白用現在_有時區的時間換成台灣時間_只取到分鐘()
        {
            var service = CreateService();
            _time.TaiwanNow = Today.AddSeconds(42);
            Assert.Equal(Today, service.RegisterParcel(Input(_householdA), _admin).ReceivedAt);

            var utc = service.RegisterParcel(Input(_householdA, receivedAt: new DateTime(2026, 12, 10, 1, 30, 15, DateTimeKind.Utc)), _admin);
            Assert.Equal(new DateTime(2026, 12, 10, 9, 30, 0), utc.ReceivedAt);

            var plain = service.RegisterParcel(Input(_householdA, receivedAt: new DateTime(2026, 12, 9, 18, 5, 0)), _admin);
            Assert.Equal(new DateTime(2026, 12, 9, 18, 5, 0), plain.ReceivedAt);

            // 電腦時鐘稍快幾分鐘的情況：5 分鐘內的「未來」仍可登記，但存成現在（不會出現領取時間早於收件時間）。
            Assert.Equal(Today, service.RegisterParcel(Input(_householdA, receivedAt: Today.AddMinutes(3)), _admin).ReceivedAt);
        }

        // ── 後台篩選與匯出 ──

        [Fact]
        public void 後台篩選_依戶別狀態收件日期與關鍵字()
        {
            var service = CreateService();
            var a1 = service.RegisterParcel(Input(_householdA, carrier: "黑貓宅急便", description: "100%純棉", receivedAt: new DateTime(2026, 12, 8, 23, 59, 0)), _admin);
            var a2 = service.RegisterParcel(Input(_householdA, carrier: "新竹物流", trackingNumber: "HCT123", receivedAt: new DateTime(2026, 12, 9, 8, 0, 0)), _admin);
            var b1 = service.RegisterParcel(Input(_householdB, carrier: "黑貓宅急便", receivedAt: new DateTime(2026, 12, 10, 0, 0, 0)), _admin);
            service.MarkPickedUp(a2.Id, new ParcelPickupInput { PickedUpBy = "本人" }, _admin);

            int[] Ids(ParcelFilter filter) => service.GetParcels(filter).Items.Select(i => i.Id).OrderBy(i => i).ToArray();

            Assert.Equal(new[] { a1.Id, a2.Id }, Ids(new ParcelFilter { HouseholdId = _householdA }));
            Assert.Equal(new[] { a1.Id, b1.Id }, Ids(new ParcelFilter { Status = ParcelStatuses.Pending }));
            Assert.Equal(new[] { a2.Id }, Ids(new ParcelFilter { Status = ParcelStatuses.PickedUp }));
            // 起訖日期都包含當天：12/9 ~ 12/9 只有 12/9 08:00 那件，不含 12/8 23:59 與 12/10 00:00。
            Assert.Equal(new[] { a2.Id }, Ids(new ParcelFilter { ReceivedFrom = new DateTime(2026, 12, 9), ReceivedTo = new DateTime(2026, 12, 9) }));
            Assert.Equal(new[] { a1.Id, b1.Id }, Ids(new ParcelFilter { Keyword = "黑貓" }));
            Assert.Equal(new[] { a2.Id }, Ids(new ParcelFilter { Keyword = "hct" }));
            // % 照字面比對，不是萬用字元。
            Assert.Equal(new[] { a1.Id }, Ids(new ParcelFilter { Keyword = "100%" }));
            Assert.Empty(Ids(new ParcelFilter { Keyword = "%%%" }));
            // 不認得的狀態當成「全部」，分頁參數不合法時用預設值。
            var all = service.GetParcels(new ParcelFilter { Status = 99, Page = -1, PageSize = 0 });
            Assert.Equal(3, all.TotalCount);
            Assert.Equal(1, all.Page);
            Assert.Equal(20, all.PageSize);
            Assert.All(all.Items, i => Assert.False(string.IsNullOrEmpty(i.HouseholdLabel)));
            // 太極端的日期當成沒填，不會因為日期運算或 SQL 的 datetime 範圍出錯。
            Assert.Equal(3, service.GetParcels(new ParcelFilter { ReceivedFrom = DateTime.MinValue, ReceivedTo = DateTime.MaxValue }).TotalCount);
            Assert.Equal(3, service.GetParcels(new ParcelFilter { ReceivedFrom = new DateTime(1, 1, 1), ReceivedTo = new DateTime(9999, 12, 31) }).TotalCount);
        }

        [Fact]
        public void 匯出超過上限_回中文訊息請縮小範圍_不默默截斷()
        {
            Execute($@"
                INSERT INTO Parcels(HouseholdId, Carrier, Description, ReceivedAt, Status, CreatedBy, CreatedAt)
                SELECT TOP ({ParcelRepository.ExportLimit + 1}) {_householdA}, N'黑貓', N'紙箱', '2026-12-01', 1, 0, GETDATE()
                FROM sys.all_objects a CROSS JOIN sys.all_objects b;");
            var service = CreateService();

            Assert.Equal($"符合條件的快遞有 {ParcelRepository.ExportLimit + 1} 件，超過一次匯出的上限 {ParcelRepository.ExportLimit} 件，請縮小日期範圍後再匯出。",
                Assert.Throws<BusinessRuleException>(() => service.ExportCsv(null)).Message);
            Assert.NotEmpty(service.ExportCsv(new ParcelFilter { ReceivedFrom = new DateTime(2026, 12, 2) }));
        }

        [Fact]
        public void 匯出CSV_有BOM與中文標題_套用篩選_防止公式注入()
        {
            var service = CreateService();
            service.RegisterParcel(Input(_householdA, carrier: "黑貓宅急便", description: "=HYPERLINK(\"http://x\")", trackingNumber: "+886"), _admin);
            var picked = service.RegisterParcel(Input(_householdB, carrier: "新竹物流", description: "書, 兩本"), _admin);
            service.MarkPickedUp(picked.Id, new ParcelPickupInput { PickedUpBy = "@代領" }, _admin);

            var bytes = service.ExportCsv(new ParcelFilter { HouseholdId = _householdA });
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
            var lines = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(l => l.Split('\n', StringSplitOptions.RemoveEmptyEntries)).ToArray();
            Assert.Equal("編號,戶別,物流業者,追蹤號碼,品項,收件時間,狀態,領取人,領取時間,退回原因,退回時間", lines[0]);
            var row = Assert.Single(lines.Skip(1));
            Assert.Contains("\"A 棟 5F-2\"", row);
            Assert.Contains("\"'=HYPERLINK(\"\"http://x\"\")\"", row);
            Assert.Contains("\"'+886\"", row);
            Assert.Contains("\"待領取\"", row);

            var all = Encoding.UTF8.GetString(service.ExportCsv(null));
            Assert.Contains("\"書, 兩本\"", all);
            Assert.Contains("\"'@代領\"", all);
            Assert.Contains("\"已領取\"", all);
        }

        [Fact]
        public void 登記領取退回_都寫入管理者操作紀錄_名稱是中文()
        {
            var service = CreateService();
            var first = service.RegisterParcel(Input(_householdA, carrier: "黑貓宅急便", description: "紙箱一件"), _admin);
            var second = service.RegisterParcel(Input(_householdA, description: new string('長', 100)), _admin);
            service.MarkPickedUp(first.Id, new ParcelPickupInput { PickedUpBy = "本人" }, _admin);
            service.MarkReturned(second.Id, new ParcelReturnInput { Reason = new string('退', 200) }, _admin);

            var logs = new AdminActionLogService(new AdminActionLogRepository(new DBmanager(TestDatabase.ConnectionString)))
                .GetLogs(new AdminActionLogFilter { AdminKeyword = _adminId.ToString(), PageSize = 50 }).Items
                .Where(l => l.ActionType is >= 300 and < 400)
                .OrderBy(l => l.Id)
                .ToList();

            Assert.Equal(new[] { "登記代收快遞", "登記代收快遞", "快遞已領取", "快遞已退回" }, logs.Select(l => l.ActionTypeText));
            Assert.All(logs, l => Assert.Equal("快遞", l.TargetTypeText));
            Assert.Equal("登記 A 棟 5F-2 的快遞：黑貓宅急便 紙箱一件", logs[0].Reason);
            Assert.Equal("A 棟 5F-2 的快遞已領取（領取人：本人）", logs[2].Reason);
            // 自由文字太長時截斷，整筆紀錄仍然寫得進去（原因欄位上限 255 字）。
            Assert.All(logs, l => Assert.True(l.Reason!.Length <= 255));
            Assert.EndsWith("…", logs[3].Reason);
        }

        private static ParcelInput Input(int householdId, string carrier = "黑貓宅急便", string description = "紙箱一件",
            string? trackingNumber = null, DateTime? receivedAt = null) => new()
        {
            HouseholdId = householdId,
            Carrier = carrier,
            Description = description,
            TrackingNumber = trackingNumber,
            ReceivedAt = receivedAt
        };

        private ParcelService CreateService()
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            return new ParcelService(
                new ParcelRepository(dbManager),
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
