using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Tests
{
    // 台灣時鐘（TaiwanClock）的測試。
    // 用途：確認全站的「現在時間」一律是台灣時間、和主機時區無關，
    // 而且可以注入假的時間來源，讓測試指定「現在」是幾點。
    // 之後若有流程要測「時間到了會怎樣」，照 FixedTimeProvider 的方式把假時鐘傳給該類別即可。
    [Collection("Database")]
    public class TaiwanClockTests
    {
        // 固定回傳指定 UTC 時間的假時間來源。
        private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => utcNow;
        }

        [Fact]
        public void 台灣時間_等於UTC加8小時_跨日也正確()
        {
            // UTC 12/31 20:30 = 台灣 1/1 04:30（跨年）。
            var clock = new TaiwanClock(new FixedTimeProvider(new DateTimeOffset(2026, 12, 31, 20, 30, 0, TimeSpan.Zero)));
            Assert.Equal(new DateTime(2027, 1, 1, 4, 30, 0), clock.Now);
            Assert.Equal(DateTimeKind.Unspecified, clock.Now.Kind);   // 和資料庫 datetime 欄位存的值一致

            Assert.Equal(new DateTime(2027, 1, 1, 4, 30, 0),
                TaiwanClock.FromUtc(new DateTime(2026, 12, 31, 20, 30, 0, DateTimeKind.Utc)));
        }

        [Fact]
        public void 真實時鐘_和UTC加8小時相差不到一分鐘()
        {
            var expected = DateTime.UtcNow.AddHours(8);
            Assert.InRange(TaiwanClock.System.Now, expected.AddMinutes(-1), expected.AddMinutes(1));
        }

        [Fact]
        public void Repository使用注入的時鐘寫入時間()
        {
            var fixedTime = new DateTime(2030, 5, 6, 7, 8, 9);
            var clock = new TaiwanClock(new FixedTimeProvider(new DateTimeOffset(fixedTime.AddHours(-8), TimeSpan.Zero)));
            var repository = new AdminActionLogRepository(new DBmanager(TestDatabase.ConnectionString), clock);
            var adminId = 800000 + Random.Shared.Next(0, 99999);

            try
            {
                repository.CreateLog(new AdminActionLogEntry
                {
                    AdminUserId = adminId,
                    ActionType = (int)AdminActionType.ForceEndUsage,
                    TargetType = (int)AdminActionTargetType.Reservation,
                    TargetId = 1,
                    Reason = "時鐘測試"
                });

                var log = Assert.Single(repository.GetLogs(new AdminActionLogFilter { AdminKeyword = adminId.ToString() }).Items);
                Assert.Equal(fixedTime, log.CreatedAt);
            }
            finally
            {
                using var connection = new SqlConnection(TestDatabase.ConnectionString);
                connection.Open();
                using var command = new SqlCommand("DELETE FROM AdminActionLogs WHERE AdminUserId = @Id", connection);
                command.Parameters.AddWithValue("@Id", adminId);
                command.ExecuteNonQuery();
            }
        }
    }
}
