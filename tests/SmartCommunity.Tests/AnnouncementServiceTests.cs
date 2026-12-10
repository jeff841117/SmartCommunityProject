using Microsoft.Data.SqlClient;

namespace SmartCommunity.Tests
{
    // 公告服務測試（第 4 階段模組二）：直接呼叫 AnnouncementService，搭配可以指定「現在幾點」的時鐘。
    // 驗證：排程上架與到期下架、依棟別篩選、未綁定戶別只看得到全體、排序、驗證訊息、下架後不能修改、操作紀錄。
    // HTTP 權限與 API 格式在 AnnouncementApiTests。
    //
    // 每個測試開始前清掉所有公告與戶別（只在 _tests 資料庫執行），建立 A、B 兩棟各一戶，
    // 住戶 ann_test_a 在 A 棟、ann_test_b 在 B 棟、ann_test_n 沒有綁定戶別。
    [Collection("Database")]
    public class AnnouncementServiceTests : IDisposable
    {
        private const string Prefix = "ann_test_";

        // 「現在」固定在 2026-12-10 10:00（台灣時間），測試裡可以把時鐘往後撥。
        private static readonly DateTime Today = new(2026, 12, 10, 10, 0, 0);

        private readonly int _adminId = 910000 + Random.Shared.Next(0, 89999);
        private readonly CurrentUser _admin;
        private readonly AdjustableTimeProvider _time = new(Today);
        private readonly CurrentUser _residentA;
        private readonly CurrentUser _residentB;
        private readonly CurrentUser _unassigned;

        // 可以撥動的假時鐘：TaiwanClock 以 UTC 計算，所以存「台灣時間 - 8 小時」。
        private sealed class AdjustableTimeProvider(DateTime taiwanNow) : TimeProvider
        {
            public DateTime TaiwanNow { get; set; } = taiwanNow;
            public override DateTimeOffset GetUtcNow() => new(TaiwanNow.AddHours(-8), TimeSpan.Zero);
        }

        public AnnouncementServiceTests()
        {
            _admin = new CurrentUser { UserId = _adminId, UserName = "ann_admin", Role = "manager" };
            Execute(@"
                DELETE FROM AnnouncementTargets;
                DELETE FROM Announcements;
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;
                DELETE FROM member WHERE userName LIKE 'ann[_]test[_]%';");
            foreach (var name in new[] { "a", "b", "n" })
            {
                Execute($@"INSERT INTO member(userName, password, age, email, phone, role, isActive)
                           VALUES(N'{Prefix}{name}', N'x', 30, N'{Prefix}{name}@example.invalid', N'0900000000', N'user', 1);");
            }

            var households = CreateHouseholdService();
            var a = households.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            var b = households.CreateHousehold(new HouseholdInput { Building = "B", Floor = "3", Unit = "1" }, _admin);
            households.AddMember(a.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
            households.AddMember(b.Id, new AddHouseholdMemberInput { UserName = Prefix + "b" }, _admin);

            _residentA = Resident("a");
            _residentB = Resident("b");
            _unassigned = Resident("n");
        }

        public void Dispose()
        {
            Execute($"DELETE FROM AdminActionLogs WHERE AdminUserId = {_adminId};");
        }

        [Fact]
        public void 設定明天上架的公告_今天住戶看不到_明天看得到()
        {
            var service = CreateService();
            var created = service.CreateAnnouncement(Input("明天停水", publishAt: Today.AddDays(1).Date.AddHours(8)), _admin);
            Assert.Equal(AnnouncementStatuses.Scheduled, created.Status);

            Assert.Empty(service.GetVisibleAnnouncements(_residentA).Items);

            _time.TaiwanNow = Today.AddDays(1);
            Assert.Equal(new[] { "明天停水" }, service.GetVisibleAnnouncements(_residentA).Items.Select(i => i.Title));
            Assert.Equal(AnnouncementStatuses.Active, service.GetAnnouncement(created.Id).Status);
        }

        [Fact]
        public void 過了下架時間_住戶看不到_後台顯示已下架()
        {
            var service = CreateService();
            var created = service.CreateAnnouncement(Input("本週活動", expireAt: Today.AddDays(2)), _admin);
            Assert.Single(service.GetVisibleAnnouncements(_residentA).Items);

            _time.TaiwanNow = Today.AddDays(2);
            Assert.Empty(service.GetVisibleAnnouncements(_residentA).Items);
            Assert.Equal(AnnouncementStatuses.Ended, service.GetAnnouncement(created.Id).Status);
            Assert.Equal(new[] { created.Id }, service.GetAnnouncements(new AnnouncementFilter { Status = AnnouncementStatuses.Ended }).Items.Select(i => i.Id));
        }

        [Fact]
        public void 指定A棟的公告_A棟看得到_B棟與未綁定戶別都看不到()
        {
            var service = CreateService();
            service.CreateAnnouncement(Input("全體公告"), _admin);
            service.CreateAnnouncement(Input("A 棟電梯保養", buildings: new() { "a" }), _admin);

            Assert.Equal(new[] { "A 棟電梯保養", "全體公告" }.OrderBy(t => t), service.GetVisibleAnnouncements(_residentA).Items.Select(i => i.Title).OrderBy(t => t));
            Assert.Equal(new[] { "全體公告" }, service.GetVisibleAnnouncements(_residentB).Items.Select(i => i.Title));
            Assert.Equal(new[] { "全體公告" }, service.GetVisibleAnnouncements(_unassigned).Items.Select(i => i.Title));
        }

        [Fact]
        public void 住戶換到別棟後_立刻改看新棟別的公告()
        {
            // 棟別每次都從戶別資料查，不是登入時記下來的，所以管理員調整戶別後立刻生效。
            var service = CreateService();
            service.CreateAnnouncement(Input("B 棟停車場", buildings: new() { "B" }), _admin);
            Assert.Empty(service.GetVisibleAnnouncements(_residentA).Items);

            var households = CreateHouseholdService();
            var aHousehold = households.GetHouseholdOfUser(_residentA.UserId!.Value)!;
            var bHousehold = households.GetHouseholdOfUser(_residentB.UserId!.Value)!;
            households.RemoveMember(aHousehold.Id, _residentA.UserId.Value, _admin);
            households.AddMember(bHousehold.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);

            Assert.Single(service.GetVisibleAnnouncements(_residentA).Items);
        }

        [Fact]
        public void 置頂公告排最前面_其餘依上架時間新到舊()
        {
            var service = CreateService();
            service.CreateAnnouncement(Input("最舊", publishAt: Today.AddDays(-3)), _admin);
            service.CreateAnnouncement(Input("置頂但較舊", publishAt: Today.AddDays(-5), isPinned: true), _admin);
            service.CreateAnnouncement(Input("最新", publishAt: Today.AddHours(-1)), _admin);

            Assert.Equal(new[] { "置頂但較舊", "最新", "最舊" }, service.GetVisibleAnnouncements(_residentA).Items.Select(i => i.Title));
        }

        [Fact]
        public void 緊急公告提示_只列出看得到的緊急公告()
        {
            var service = CreateService();
            service.CreateAnnouncement(Input("一般公告"), _admin);
            service.CreateAnnouncement(Input("B 棟停電", category: AnnouncementCategories.Emergency, buildings: new() { "B" }), _admin);
            service.CreateAnnouncement(Input("全區停水", category: AnnouncementCategories.Emergency), _admin);

            Assert.Equal(new[] { "全區停水" }, service.GetVisibleEmergencies(_residentA).Select(i => i.Title));
            Assert.Equal(new[] { "全區停水", "B 棟停電" }.OrderBy(t => t), service.GetVisibleEmergencies(_residentB).Select(i => i.Title).OrderBy(t => t));
            Assert.Empty(service.GetVisibleEmergencies(CurrentUser.Anonymous));
        }

        public static TheoryData<string?, string?, int?, string> InvalidInputs => new()
        {
            { "", "內容", AnnouncementCategories.General, "請填寫公告標題。" },
            { new string('標', 101), "內容", AnnouncementCategories.General, "公告標題最多 100 個字。" },
            { "標題", "   ", AnnouncementCategories.General, "請填寫公告內容。" },
            { "標題", new string('文', 4001), AnnouncementCategories.General, "公告內容最多 4000 個字。" },
            { "標題", "內容", null, "請選擇公告分類。" },
            { "標題", "內容", 9, "請選擇公告分類。" }
        };

        [Theory]
        [MemberData(nameof(InvalidInputs))]
        public void 欄位驗證_回中文訊息_不寫入資料(string? title, string? content, int? category, string expected)
        {
            var error = Assert.Throws<BusinessRuleException>(() =>
                CreateService().CreateAnnouncement(new AnnouncementInput { Title = title, Content = content, Category = category }, _admin));
            Assert.Equal(expected, error.Message);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Announcements"));
        }

        [Fact]
        public void 時間與棟別驗證_回中文訊息()
        {
            var service = CreateService();
            Assert.Equal("下架時間必須晚於上架時間。", Assert.Throws<BusinessRuleException>(() =>
                service.CreateAnnouncement(Input("x", publishAt: Today.AddDays(2), expireAt: Today.AddDays(1)), _admin)).Message);
            Assert.Equal("下架時間已經過了，請設定未來的時間；長期公告請留白。", Assert.Throws<BusinessRuleException>(() =>
                service.CreateAnnouncement(Input("x", publishAt: Today.AddDays(-3), expireAt: Today.AddDays(-1)), _admin)).Message);
            Assert.Equal("上架時間不正確，請重新選擇。", Assert.Throws<BusinessRuleException>(() =>
                service.CreateAnnouncement(Input("x", publishAt: new DateTime(202, 1, 1)), _admin)).Message);
            Assert.Equal("「C」棟目前沒有任何啟用中的戶別，請重新選擇發送對象。", Assert.Throws<BusinessRuleException>(() =>
                service.CreateAnnouncement(Input("x", buildings: new() { "A", "c" }), _admin)).Message);
            Assert.Equal("請填寫公告標題。", Assert.Throws<BusinessRuleException>(() => service.CreateAnnouncement(null, _admin)).Message);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Announcements"));
        }

        [Fact]
        public void 修改公告_可以改對象與內容_下架後不能再修改()
        {
            var service = CreateService();
            var created = service.CreateAnnouncement(Input("原標題", buildings: new() { "A" }), _admin);

            var updated = service.UpdateAnnouncement(created.Id, Input("新標題", buildings: new() { "B", "A" }), _admin);
            Assert.Equal("新標題", updated.Title);
            Assert.Equal(new[] { "A", "B" }, updated.Buildings);
            Assert.Equal("A 棟、B 棟", updated.AudienceText);

            service.WithdrawAnnouncement(created.Id, _admin);
            Assert.Empty(service.GetVisibleAnnouncements(_residentA).Items);
            Assert.Equal("這則公告已下架，不能再修改。", Assert.Throws<BusinessRuleException>(() =>
                service.UpdateAnnouncement(created.Id, Input("再改"), _admin)).Message);
            Assert.Equal("這則公告已經下架了。", Assert.Throws<BusinessRuleException>(() =>
                service.WithdrawAnnouncement(created.Id, _admin)).Message);
            Assert.Equal("找不到這則公告，請重新整理頁面。", Assert.Throws<BusinessRuleException>(() =>
                service.UpdateAnnouncement(999999, Input("x"), _admin)).Message);
        }

        [Fact]
        public void 內容保留換行_前後空白去掉_時間取到分鐘()
        {
            var created = CreateService().CreateAnnouncement(new AnnouncementInput
            {
                Title = "  標題  ",
                Content = "第一行\r\n第二行\n",
                Category = AnnouncementCategories.General,
                PublishAt = Today.AddMinutes(30).AddSeconds(45)
            }, _admin);

            Assert.Equal("標題", created.Title);
            Assert.Equal("第一行\n第二行", created.Content);
            Assert.Equal(Today.AddMinutes(30), created.PublishAt);
        }

        [Fact]
        public void 帶時區的時間_換算成台灣時間存入()
        {
            // Swagger 或其他程式可能送 UTC（結尾 Z）或 +08:00 的時間；網頁表單送的是沒有時區的台灣時間。
            var service = CreateService();
            var utc = service.CreateAnnouncement(Input("UTC", publishAt: new DateTime(2026, 12, 11, 1, 0, 0, DateTimeKind.Utc)), _admin);
            Assert.Equal(new DateTime(2026, 12, 11, 9, 0, 0), utc.PublishAt);

            var offset = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.FromHours(8)).LocalDateTime;   // System.Text.Json 對 +08:00 的處理方式
            var local = service.CreateAnnouncement(Input("+08:00", publishAt: offset), _admin);
            Assert.Equal(new DateTime(2026, 12, 11, 9, 0, 0), local.PublishAt);

            var plain = service.CreateAnnouncement(Input("沒有時區", publishAt: new DateTime(2026, 12, 11, 9, 0, 0)), _admin);
            Assert.Equal(new DateTime(2026, 12, 11, 9, 0, 0), plain.PublishAt);
        }

        [Fact]
        public void 某棟已沒有啟用中的戶別_原本指定該棟的公告仍可修改_但不能新加入()
        {
            var service = CreateService();
            var created = service.CreateAnnouncement(Input("B 棟公告", buildings: new() { "B" }), _admin);
            Execute("UPDATE Households SET IsActive = 0 WHERE Building = N'B';");

            var updated = service.UpdateAnnouncement(created.Id, Input("B 棟公告（修正錯字）", buildings: new() { "B" }), _admin);
            Assert.Equal("B 棟公告（修正錯字）", updated.Title);

            var other = service.CreateAnnouncement(Input("A 棟公告", buildings: new() { "A" }), _admin);
            Assert.Equal("「B」棟目前沒有任何啟用中的戶別，請重新選擇發送對象。", Assert.Throws<BusinessRuleException>(() =>
                service.UpdateAnnouncement(other.Id, Input("A 棟公告", buildings: new() { "A", "B" }), _admin)).Message);
        }

        [Fact]
        public void 新增修改下架_都寫入管理者操作紀錄_名稱是中文()
        {
            var service = CreateService();
            var created = service.CreateAnnouncement(Input("電梯保養", buildings: new() { "A" }), _admin);
            service.UpdateAnnouncement(created.Id, Input("電梯保養（改期）"), _admin);
            service.WithdrawAnnouncement(created.Id, _admin);

            var logs = new AdminActionLogService(new AdminActionLogRepository(new DBmanager(TestDatabase.ConnectionString)))
                .GetLogs(new AdminActionLogFilter { AdminKeyword = _adminId.ToString(), PageSize = 50 }).Items
                .Where(l => l.ActionType is >= 200 and < 300 && l.TargetId == created.Id)
                .OrderBy(l => l.ActionType)
                .ToList();

            Assert.Equal(new[] { "新增公告", "修改公告", "下架公告" }, logs.Select(l => l.ActionTypeText));
            Assert.All(logs, l => Assert.Equal("公告", l.TargetTypeText));
            Assert.Equal("新增公告「電梯保養」（一般，A 棟）", logs[0].Reason);
        }

        private AnnouncementInput Input(string title, int category = AnnouncementCategories.General, DateTime? publishAt = null,
            DateTime? expireAt = null, bool isPinned = false, List<string>? buildings = null) => new()
        {
            Title = title,
            Content = title + " 的內容",
            Category = category,
            PublishAt = publishAt,
            ExpireAt = expireAt,
            IsPinned = isPinned,
            Buildings = buildings
        };

        private AnnouncementService CreateService()
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            return new AnnouncementService(
                new AnnouncementRepository(dbManager),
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
