using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 管理者操作紀錄（稽核）的讀寫測試。
    // 用途：Repository 改用 Dapper 時，確認寫入、每一種篩選條件、分頁與匯出的結果都和原本一樣。
    // 每個測試用一個不會和真實會員撞號的管理員編號，查詢時一律帶這個編號當關鍵字，只看自己寫入的紀錄。
    // 之後若新增篩選條件：在 SeedLogs 補一筆能區分的資料，再加一段斷言即可。
    [Collection("Database")]
    public class AdminActionLogRepositoryTests
    {
        private static AdminActionLogRepository CreateRepository() =>
            new(new DBmanager(TestDatabase.ConnectionString));

        // 測試用管理員編號：900000 起的亂數，member 表不會有這種 id，
        // 所以顯示名稱會走「管理員#編號」的備援。
        private static int NewAdminId() => 900000 + Random.Shared.Next(0, 99999);

        private static void DeleteLogs(int adminId)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("DELETE FROM AdminActionLogs WHERE AdminUserId = @Id", connection);
            command.Parameters.AddWithValue("@Id", adminId);
            command.ExecuteNonQuery();
        }

        // 寫入三筆可以互相區分的紀錄（寫入順序 = 時間由舊到新）。
        private static void SeedLogs(AdminActionLogRepository repository, int adminId)
        {
            repository.CreateLog(new AdminActionLogEntry
            {
                AdminUserId = adminId,
                ActionType = (int)AdminActionType.ForceEndUsage,
                TargetType = (int)AdminActionTargetType.Reservation,
                TargetId = 11,
                Reason = "設備故障提前結束"
            });
            repository.CreateLog(new AdminActionLogEntry
            {
                AdminUserId = adminId,
                ActionType = (int)AdminActionType.ForceCancelQueue,
                TargetType = (int)AdminActionTargetType.WaitingQueue,
                TargetId = 22,
                Reason = "   " // 空白原因要存成 NULL
            });
            repository.CreateLog(new AdminActionLogEntry
            {
                AdminUserId = adminId,
                ActionType = (int)AdminActionType.ForceCancelScheduledReservation,
                TargetType = (int)AdminActionTargetType.Reservation,
                TargetId = 33,
                Reason = "使用者請假"
            });
        }

        private static AdminActionLogFilter FilterFor(int adminId) => new()
        {
            AdminKeyword = adminId.ToString()
        };

        [Fact]
        public void 寫入後查詢_欄位與顯示文字都正確()
        {
            var adminId = NewAdminId();
            DeleteLogs(adminId);
            var repository = CreateRepository();
            var before = DateTime.UtcNow.AddHours(8).AddMinutes(-1);

            try
            {
                SeedLogs(repository, adminId);

                var result = repository.GetLogs(FilterFor(adminId));

                Assert.Equal(3, result.TotalCount);
                Assert.Equal(1, result.Page);
                Assert.Equal(20, result.PageSize);
                // 最新的排最前面。
                Assert.Equal(new[] { 33, 22, 11 }, result.Items.Select(i => i.TargetId));

                var cancelQueue = result.Items.Single(i => i.TargetId == 22);
                Assert.True(cancelQueue.Id > 0);
                Assert.Equal(adminId, cancelQueue.AdminUserId);
                Assert.Equal($"管理員#{adminId}", cancelQueue.AdminUserName);
                Assert.Equal((int)AdminActionType.ForceCancelQueue, cancelQueue.ActionType);
                Assert.Equal(AdminActionLogDisplayHelper.GetActionTypeText((int)AdminActionType.ForceCancelQueue), cancelQueue.ActionTypeText);
                Assert.Equal((int)AdminActionTargetType.WaitingQueue, cancelQueue.TargetType);
                Assert.Equal(AdminActionLogDisplayHelper.GetTargetTypeText((int)AdminActionTargetType.WaitingQueue), cancelQueue.TargetTypeText);
                Assert.Null(cancelQueue.Reason);
                // 寫入時間是台灣時間。
                Assert.InRange(cancelQueue.CreatedAt, before, DateTime.UtcNow.AddHours(8).AddMinutes(1));

                Assert.Equal("設備故障提前結束", result.Items.Single(i => i.TargetId == 11).Reason);
            }
            finally
            {
                DeleteLogs(adminId);
            }
        }

        [Fact]
        public void 每一種篩選條件與分頁_結果正確()
        {
            var adminId = NewAdminId();
            DeleteLogs(adminId);
            var repository = CreateRepository();
            var today = DateTime.UtcNow.AddHours(8).Date;

            try
            {
                SeedLogs(repository, adminId);

                List<int> TargetIds(AdminActionLogFilter filter) =>
                    repository.GetLogs(filter).Items.Select(i => i.TargetId).ToList();

                // 操作類型
                var byAction = FilterFor(adminId);
                byAction.ActionType = (int)AdminActionType.ForceEndUsage;
                Assert.Equal(new List<int> { 11 }, TargetIds(byAction));

                // 目標類型
                var byTarget = FilterFor(adminId);
                byTarget.TargetType = (int)AdminActionTargetType.Reservation;
                Assert.Equal(new List<int> { 33, 11 }, TargetIds(byTarget));

                // 0 代表「不篩選」
                var zeroMeansAll = FilterFor(adminId);
                zeroMeansAll.ActionType = 0;
                zeroMeansAll.TargetType = 0;
                Assert.Equal(3, repository.GetLogs(zeroMeansAll).TotalCount);

                // 關鍵字比對原因
                var byReason = FilterFor(adminId);
                byReason.Keyword = " 請假 ";
                Assert.Equal(new List<int> { 33 }, TargetIds(byReason));

                // 關鍵字比對目標編號
                var byTargetId = FilterFor(adminId);
                byTargetId.Keyword = "22";
                Assert.Equal(new List<int> { 22 }, TargetIds(byTargetId));

                // 日期區間：今天含在內；明天開始則查不到；結束日到昨天也查不到
                var todayRange = FilterFor(adminId);
                todayRange.StartDate = today;
                todayRange.EndDate = today;
                Assert.Equal(3, repository.GetLogs(todayRange).TotalCount);

                var fromTomorrow = FilterFor(adminId);
                fromTomorrow.StartDate = today.AddDays(1);
                Assert.Equal(0, repository.GetLogs(fromTomorrow).TotalCount);

                var untilYesterday = FilterFor(adminId);
                untilYesterday.EndDate = today.AddDays(-1);
                Assert.Equal(0, repository.GetLogs(untilYesterday).TotalCount);

                // 分頁：每頁 2 筆，第 2 頁只剩最舊的一筆，總數仍是 3
                var page2 = FilterFor(adminId);
                page2.PageSize = 2;
                page2.Page = 2;
                var page2Result = repository.GetLogs(page2);
                Assert.Equal(3, page2Result.TotalCount);
                Assert.Equal(2, page2Result.TotalPages);
                Assert.Equal(new[] { 11 }, page2Result.Items.Select(i => i.TargetId));

                // 不合理的分頁參數會被修正：頁碼至少 1、每頁最多 100
                var badPaging = FilterFor(adminId);
                badPaging.Page = 0;
                badPaging.PageSize = 500;
                var badPagingResult = repository.GetLogs(badPaging);
                Assert.Equal(1, badPagingResult.Page);
                Assert.Equal(100, badPagingResult.PageSize);
            }
            finally
            {
                DeleteLogs(adminId);
            }
        }

        [Fact]
        public void 匯出_套用篩選與筆數上限且不分頁()
        {
            var adminId = NewAdminId();
            DeleteLogs(adminId);
            var repository = CreateRepository();

            try
            {
                SeedLogs(repository, adminId);

                var filter = FilterFor(adminId);
                filter.PageSize = 1; // 匯出不看分頁設定
                Assert.Equal(new[] { 33, 22, 11 }, repository.ExportLogs(filter).Select(i => i.TargetId));

                Assert.Equal(new[] { 33, 22 }, repository.ExportLogs(FilterFor(adminId), maxRows: 2).Select(i => i.TargetId));

                var byTarget = FilterFor(adminId);
                byTarget.TargetType = (int)AdminActionTargetType.WaitingQueue;
                var exported = Assert.Single(repository.ExportLogs(byTarget));
                Assert.Equal($"管理員#{adminId}", exported.AdminUserName);
                Assert.Equal(AdminActionLogDisplayHelper.GetActionTypeText((int)AdminActionType.ForceCancelQueue), exported.ActionTypeText);
            }
            finally
            {
                DeleteLogs(adminId);
            }
        }
    }
}
