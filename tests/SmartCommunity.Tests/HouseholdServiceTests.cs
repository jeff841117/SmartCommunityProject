using Microsoft.Data.SqlClient;

namespace SmartCommunity.Tests
{
    // 住戶／房號的業務規則測試（第 4 階段模組一，完成標準見 docs/PHASE4_NEW_MODULES_PLAN.md 第 3 節）。
    // 直接呼叫 HouseholdService（連測試資料庫），驗證門牌格式、成員與戶長規則、停用條件、操作紀錄，
    // 以及兩位管理員同時操作時資料仍然正確。HTTP 權限與 API 格式在 HouseholdApiTests。
    //
    // 每個測試開始前清掉所有戶別（只在 _tests 資料庫執行），並重建 hh_test_ 開頭的測試帳號。
    // 之後新增規則：在這裡補一個會觸發該規則的情境，並同時檢查資料庫狀態與中文訊息。
    [Collection("Database")]
    public class HouseholdServiceTests : IDisposable
    {
        private const string Prefix = "hh_test_";

        // 測試用管理員編號：900000 起的亂數，不會和真實帳號撞號；結束時刪掉這個編號寫入的操作紀錄。
        private readonly int _adminId = 900000 + Random.Shared.Next(0, 99999);
        private readonly CurrentUser _admin;

        public HouseholdServiceTests()
        {
            _admin = new CurrentUser { UserId = _adminId, UserName = "hh_admin", Role = "manager" };
            Execute(@"
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;
                DELETE FROM member WHERE userName LIKE 'hh[_]test[_]%';");
            foreach (var name in new[] { "a", "b", "c", "d" })
            {
                Execute($@"INSERT INTO member(userName, password, age, email, phone, role, isActive)
                           VALUES(N'{Prefix}{name}', N'x', 30, N'{Prefix}{name}@example.invalid', N'0900000000', N'user', 1);");
            }
        }

        public void Dispose()
        {
            Execute($"DELETE FROM AdminActionLogs WHERE AdminUserId = {_adminId};");
        }

        private static HouseholdService CreateService()
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            return new HouseholdService(
                new HouseholdRepository(dbManager),
                new AdminActionLogService(new AdminActionLogRepository(dbManager)));
        }

        [Fact]
        public void 新增戶別_門牌格式統一_同一門牌不能重複()
        {
            var service = CreateService();

            var created = service.CreateHousehold(new HouseholdInput { Building = " a ", Floor = "5F", Unit = "2" }, _admin);
            Assert.Equal("A 棟 5F-2", created.Label);
            Assert.True(created.IsActive);

            // 「5樓」和「5F」都視為 5 樓，大小寫也一樣，所以算重複。
            var duplicate = Assert.Throws<BusinessRuleException>(() =>
                service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5樓", Unit = "2" }, _admin));
            Assert.Equal("A 棟 5F-2 已經建立過了，同一個門牌不能重複。", duplicate.Message);

            // 編輯成另一戶已經用掉的門牌，也要擋。
            var other = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "3" }, _admin);
            Assert.Throws<BusinessRuleException>(() =>
                service.UpdateHousehold(other.Id, new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin));
        }

        [Theory]
        [InlineData("", "5", "2", "請填寫棟別、樓層與門牌。")]
        [InlineData("A", "五樓", "2", "樓層請輸入數字，例如 5；地下樓層用 B1、B2。")]
        [InlineData("A B", "5", "2", "棟別只能是中英文字或數字，最多 10 個字，例如 A 或 甲。")]
        [InlineData("A", "5", "2/1", "門牌只能是中英文字、數字或 -，最多 10 個字，例如 2 或 2-1。")]
        public void 門牌欄位驗證_回傳中文訊息(string building, string floor, string unit, string expected)
        {
            var error = Assert.Throws<BusinessRuleException>(() =>
                CreateService().CreateHousehold(new HouseholdInput { Building = building, Floor = floor, Unit = unit }, _admin));
            Assert.Equal(expected, error.Message);
        }

        [Fact]
        public void 地下樓層與中文棟別_可以建立()
        {
            var created = CreateService().CreateHousehold(new HouseholdInput { Building = "甲", Floor = "b1", Unit = "2-1" }, _admin);
            Assert.Equal("甲 棟 B1F-2-1", created.Label);
        }

        [Fact]
        public void 加入兩位成員並指定戶長_再指定另一位時_原戶長改回一般成員()
        {
            var service = CreateService();
            var household = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);

            service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
            var detail = service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "b" }, _admin);
            Assert.Equal(2, detail.Members.Count);
            Assert.DoesNotContain(detail.Members, m => m.IsHouseholdHead);

            var a = detail.Members.Single(m => m.UserName == Prefix + "a");
            var b = detail.Members.Single(m => m.UserName == Prefix + "b");

            detail = service.SetHead(household.Id, new SetHouseholdHeadInput { UserId = a.UserId }, _admin);
            Assert.True(detail.Members.Single(m => m.UserId == a.UserId).IsHouseholdHead);

            detail = service.SetHead(household.Id, new SetHouseholdHeadInput { UserId = b.UserId }, _admin);
            Assert.False(detail.Members.Single(m => m.UserId == a.UserId).IsHouseholdHead);
            Assert.True(detail.Members.Single(m => m.UserId == b.UserId).IsHouseholdHead);
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM member WHERE HouseholdId = {household.Id} AND IsHouseholdHead = 1"));
        }

        [Fact]
        public void 已屬於其他戶的帳號_不能加入_訊息說明原本的戶別()
        {
            var service = CreateService();
            var first = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            var second = service.CreateHousehold(new HouseholdInput { Building = "B", Floor = "3", Unit = "1" }, _admin);
            service.AddMember(first.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);

            var error = Assert.Throws<BusinessRuleException>(() =>
                service.AddMember(second.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin));
            Assert.Equal($"帳號「{Prefix}a」已經屬於 A 棟 5F-2，請先從原本的戶別移出。", error.Message);

            var again = Assert.Throws<BusinessRuleException>(() =>
                service.AddMember(first.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin));
            Assert.Equal($"帳號「{Prefix}a」已經是這一戶的成員。", again.Message);

            var missing = Assert.Throws<BusinessRuleException>(() =>
                service.AddMember(first.Id, new AddHouseholdMemberInput { UserName = "hh_test_nobody" }, _admin));
            Assert.Equal("找不到帳號「hh_test_nobody」。", missing.Message);
        }

        [Fact]
        public void 停用帳號不能加入住戶()
        {
            var service = CreateService();
            var household = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            Execute($"UPDATE member SET isActive = 0 WHERE userName = N'{Prefix}c';");

            var error = Assert.Throws<BusinessRuleException>(() =>
                service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "c" }, _admin));
            Assert.Equal($"帳號「{Prefix}c」已停用，不能加入住戶。", error.Message);
        }

        [Fact]
        public void 還有成員時不能停用_移出後可以停用_停用後不能加入成員()
        {
            var service = CreateService();
            var household = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            var detail = service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
            var memberId = detail.Members.Single().UserId;

            var blocked = Assert.Throws<BusinessRuleException>(() => service.DeactivateHousehold(household.Id, _admin));
            Assert.Equal("這一戶還有 1 位成員，請先移出所有成員再停用。", blocked.Message);

            service.RemoveMember(household.Id, memberId, _admin);
            service.DeactivateHousehold(household.Id, _admin);
            Assert.False(service.GetDetail(household.Id).IsActive);

            var addToInactive = Assert.Throws<BusinessRuleException>(() =>
                service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin));
            Assert.Equal("這一戶已停用，不能加入成員。", addToInactive.Message);

            service.ActivateHousehold(household.Id, _admin);
            Assert.True(service.GetDetail(household.Id).IsActive);
        }

        [Fact]
        public void 移出戶長時_戶長身分一併取消()
        {
            var service = CreateService();
            var household = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            var detail = service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
            var userId = detail.Members.Single().UserId;
            service.SetHead(household.Id, new SetHouseholdHeadInput { UserId = userId }, _admin);

            service.RemoveMember(household.Id, userId, _admin);

            Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM member WHERE id = {userId} AND (HouseholdId IS NOT NULL OR IsHouseholdHead = 1)"));
        }

        [Fact]
        public void 每個操作都寫入管理者操作紀錄_名稱是中文()
        {
            var service = CreateService();
            var household = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);

            var logs = new AdminActionLogService(new AdminActionLogRepository(new DBmanager(TestDatabase.ConnectionString)))
                .GetLogs(new AdminActionLogFilter { AdminKeyword = _adminId.ToString(), PageSize = 50 }).Items;

            var create = Assert.Single(logs, l => l.ActionType == HouseholdAuditCodes.CreateHousehold);
            Assert.Equal("新增戶別", create.ActionTypeText);
            Assert.Equal("戶別", create.TargetTypeText);
            Assert.Equal(household.Id, create.TargetId);
            Assert.Equal("新增戶別 A 棟 5F-2", create.Reason);

            var add = Assert.Single(logs, l => l.ActionType == HouseholdAuditCodes.AddMember);
            Assert.Equal("加入住戶成員", add.ActionTypeText);
            Assert.Equal($"帳號 {Prefix}a 加入 A 棟 5F-2", add.Reason);
        }

        [Fact]
        public async Task 兩位管理員同時把同一個帳號加入不同戶_只有一戶成功()
        {
            var setup = CreateService();
            var first = setup.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            var second = setup.CreateHousehold(new HouseholdInput { Building = "B", Floor = "3", Unit = "1" }, _admin);
            var targets = new[] { first.Id, second.Id };

            var results = await TestDatabase.RunConcurrently(2, index =>
            {
                try
                {
                    CreateService().AddMember(targets[index], new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
                    return true;
                }
                catch (BusinessRuleException)
                {
                    return false;
                }
            });

            Assert.Equal(1, results.Count(success => success));
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM member WHERE userName = N'{Prefix}a' AND HouseholdId IS NOT NULL"));
        }

        [Fact]
        public async Task 同時指定不同戶長_最後只有一位戶長()
        {
            var setup = CreateService();
            var household = setup.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            foreach (var name in new[] { "a", "b", "c" })
            {
                setup.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + name }, _admin);
            }

            var memberIds = setup.GetDetail(household.Id).Members.Select(m => m.UserId).ToArray();
            await TestDatabase.RunConcurrently(memberIds.Length, index =>
            {
                CreateService().SetHead(household.Id, new SetHouseholdHeadInput { UserId = memberIds[index] }, _admin);
                return true;
            });

            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM member WHERE HouseholdId = {household.Id} AND IsHouseholdHead = 1"));
        }

        [Fact]
        public async Task 同時加入成員與停用戶別_不會出現已停用但有成員的戶()
        {
            // 兩個操作各自檢查對方的條件（加入：戶別仍啟用；停用：沒有成員），若沒有鎖住同一筆戶別，
            // 可能兩邊都成功。時間差不一定每次都碰得到，所以重複多輪，每輪都檢查結果。
            var setup = CreateService();
            var userId = Scalar($"SELECT id FROM member WHERE userName = N'{Prefix}a'");
            for (var round = 0; round < 30; round++)
            {
                Execute($"UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE id = {userId};");
                var household = setup.CreateHousehold(new HouseholdInput { Building = "R", Floor = "1", Unit = (round + 1).ToString() }, _admin);

                await TestDatabase.RunConcurrently(2, index =>
                {
                    try
                    {
                        if (index == 0)
                        {
                            CreateService().AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
                        }
                        else
                        {
                            CreateService().DeactivateHousehold(household.Id, _admin);
                        }
                        return true;
                    }
                    catch (BusinessRuleException)
                    {
                        return false;
                    }
                });

                Assert.Equal(0, Scalar($@"SELECT COUNT(*) FROM Households h
                    WHERE h.Id = {household.Id} AND h.IsActive = 0 AND EXISTS (SELECT 1 FROM member m WHERE m.HouseholdId = h.Id)"));
            }
        }

        [Fact]
        public async Task 指定戶長進行中_被指定的成員一直鎖住到交易結束_移出要排隊()
        {
            // 「先指定、再移出」和「指定到一半被移出」最後的資料一樣，用結果分不出來，所以改測鎖有沒有持有到交易結束：
            // 1. 另一條連線先鎖住原戶長那一列，讓 SetHead 確認完「是成員」之後，卡在「取消原戶長」那一步；
            // 2. 這時用第三條連線移出被指定的成員，若 SetHead 有鎖住他，移出必須等鎖逾時（錯誤 1222）；
            //    舊寫法讀完就放鎖，移出會立刻成功，這個測試就會失敗。
            var setup = CreateService();
            var household = setup.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            setup.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
            setup.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "b" }, _admin);
            var headId = Scalar($"SELECT id FROM member WHERE userName = N'{Prefix}a'");
            var targetId = Scalar($"SELECT id FROM member WHERE userName = N'{Prefix}b'");
            setup.SetHead(household.Id, new SetHouseholdHeadInput { UserId = headId }, _admin);

            using var blocker = new SqlConnection(TestDatabase.ConnectionString);
            blocker.Open();
            using var blockerTransaction = blocker.BeginTransaction();
            using (var hold = new SqlCommand($"UPDATE member SET phone = phone WHERE id = {headId};", blocker, blockerTransaction))
            {
                hold.ExecuteNonQuery();
            }

            // 直接呼叫 Repository：服務層在進交易前會先讀成員名單，會在那裡就被原戶長那一列擋住，測不到交易裡的鎖。
            var repository = new HouseholdRepository(new DBmanager(TestDatabase.ConnectionString));
            var setHead = Task.Run(() => repository.SetHead(household.Id, targetId));
            await Task.Delay(500);
            Assert.False(setHead.IsCompleted, "SetHead 應該卡在等待原戶長那一列的鎖");

            using (var remover = new SqlConnection(TestDatabase.ConnectionString))
            {
                remover.Open();
                using var remove = new SqlCommand($"SET LOCK_TIMEOUT 500; UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE id = {targetId};", remover);
                var error = Assert.Throws<SqlException>(() => remove.ExecuteNonQuery());
                Assert.Equal(1222, error.Number);   // 等鎖逾時：SetHead 一直鎖著被指定的成員
            }

            blockerTransaction.Rollback();
            Assert.True(await setHead);
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM member WHERE id = {targetId} AND IsHouseholdHead = 1 AND HouseholdId = {household.Id}"));
            Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM member WHERE id = {headId} AND IsHouseholdHead = 1"));
        }

        [Fact]
        public void 戶別查詢介面_給其他模組使用_停用的戶不列入()
        {
            var service = CreateService();
            var active = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "10", Unit = "1" }, _admin);
            var earlier = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "2", Unit = "1" }, _admin);
            var inactive = service.CreateHousehold(new HouseholdInput { Building = "B", Floor = "1", Unit = "1" }, _admin);
            service.DeactivateHousehold(inactive.Id, _admin);
            service.AddMember(active.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);

            IHouseholdDirectory directory = service;
            var userId = Scalar($"SELECT id FROM member WHERE userName = N'{Prefix}a'");

            Assert.Equal("A 棟 10F-1", directory.GetHouseholdOfUser(userId)?.Label);
            Assert.Null(directory.GetHouseholdOfUser(Scalar($"SELECT id FROM member WHERE userName = N'{Prefix}b'")));
            // 依樓層數字排序：2F 在 10F 前面。
            Assert.Equal(new[] { earlier.Id, active.Id }, directory.GetActiveHouseholds().Select(h => h.Id).ToArray());
        }

        [Fact]
        public void 列表排序_地下樓層在前_樓層與門牌依數字大小()
        {
            // B 棟：12F、B1、2F、B10 → 地下樓層在前（B1、B10），地上依數字（2F、12F）。
            var service = CreateService();
            foreach (var floor in new[] { "12", "B1", "2", "B10" })
            {
                service.CreateHousehold(new HouseholdInput { Building = "B", Floor = floor, Unit = "1" }, _admin);
            }

            var labels = service.GetHouseholds(new HouseholdFilter { Building = "B" }).Items.Select(h => h.Label).ToArray();
            Assert.Equal(new[] { "B 棟 B1F-1", "B 棟 B10F-1", "B 棟 2F-1", "B 棟 12F-1" }, labels);
        }

        [Fact]
        public void 我的住戶_一般成員看不到名單_戶長看得到_未綁定顯示尚未綁定()
        {
            var service = CreateService();
            var household = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);
            var detail = service.AddMember(household.Id, new AddHouseholdMemberInput { UserName = Prefix + "b" }, _admin);
            var head = detail.Members.Single(m => m.UserName == Prefix + "a");
            var member = detail.Members.Single(m => m.UserName == Prefix + "b");
            service.SetHead(household.Id, new SetHouseholdHeadInput { UserId = head.UserId }, _admin);

            var asMember = service.GetMyHousehold(new CurrentUser { UserId = member.UserId, UserName = member.UserName });
            Assert.True(asMember.HasHousehold);
            Assert.Equal("A 棟 5F-2", asMember.Label);
            Assert.False(asMember.IsHouseholdHead);
            Assert.False(asMember.CanSeeMembers);
            Assert.Empty(asMember.Members);

            var asHead = service.GetMyHousehold(new CurrentUser { UserId = head.UserId, UserName = head.UserName });
            Assert.True(asHead.CanSeeMembers);
            Assert.Equal(new[] { Prefix + "a", Prefix + "b" }, asHead.Members.Select(m => m.UserName).ToArray());

            var unbound = Scalar($"SELECT id FROM member WHERE userName = N'{Prefix}c'");
            Assert.False(service.GetMyHousehold(new CurrentUser { UserId = unbound, UserName = Prefix + "c" }).HasHousehold);
        }

        [Fact]
        public void 住戶列表_可依棟別關鍵字與是否有成員篩選()
        {
            var service = CreateService();
            var a52 = service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "5", Unit = "2" }, _admin);
            service.CreateHousehold(new HouseholdInput { Building = "A", Floor = "6", Unit = "1" }, _admin);
            service.CreateHousehold(new HouseholdInput { Building = "B", Floor = "5", Unit = "2" }, _admin);
            service.AddMember(a52.Id, new AddHouseholdMemberInput { UserName = Prefix + "a" }, _admin);

            Assert.Equal(2, service.GetHouseholds(new HouseholdFilter { Building = "A" }).TotalCount);
            Assert.Equal(new[] { a52.Id }, service.GetHouseholds(new HouseholdFilter { Keyword = Prefix + "a" }).Items.Select(h => h.Id).ToArray());
            Assert.Equal(new[] { a52.Id }, service.GetHouseholds(new HouseholdFilter { Occupancy = "occupied" }).Items.Select(h => h.Id).ToArray());
            Assert.Equal(2, service.GetHouseholds(new HouseholdFilter { Occupancy = "empty" }).TotalCount);

            var row = service.GetHouseholds(new HouseholdFilter { Keyword = Prefix + "a" }).Items.Single();
            Assert.Equal(1, row.MemberCount);
            Assert.Null(row.HeadUserName);
        }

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
