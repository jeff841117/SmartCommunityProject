using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SmartCommunity.Tests
{
    // 錯誤紀錄測試：背景檢查過期預約、排隊補位、稽核紀錄寫入出錯時，錯誤要以 Error 等級寫進 ILogger，並附上例外。
    // 以前用 Console.WriteLine，正式站的 log 看不出等級、也沒有堆疊，很難追查。
    // 做法：讓 Repository 連到一個不存在的資料庫（名稱仍以 _tests 結尾），開連線時一定失敗。
    // 之後若有其他 Repository 改用 ILogger，照這個模式補一個情境即可。
    [Collection("Database")]
    public class RepositoryErrorLoggingTests : IClassFixture<AuthenticationTests.SiteFactory>
    {
        private readonly AuthenticationTests.SiteFactory _factory;

        public RepositoryErrorLoggingTests(AuthenticationTests.SiteFactory factory)
        {
            _factory = factory;
        }

        // 連到不存在的資料庫：LocalDB 會立刻回「無法開啟資料庫」，不用等網路逾時。
        private static DBmanager BrokenDatabase()
        {
            var builder = new SqlConnectionStringBuilder(TestDatabase.ConnectionString)
            {
                InitialCatalog = "sql_db_does_not_exist_tests",
                ConnectTimeout = 5
            };
            return new DBmanager(builder.ConnectionString);
        }

        [Fact]
        public void 檢查過期預約失敗時_寫入Error等級並附上例外_不往外拋()
        {
            var dbManager = BrokenDatabase();
            var notifier = new EquipmentStateNotifier(dbManager);
            var coordinator = new QueueProcessingCoordinator(new QueueRepository(dbManager, notifier));
            var logger = new CapturingLogger<ReservationRepository>();
            var repository = new ReservationRepository(dbManager, notifier, coordinator, logger: logger);

            repository.AutoCompleteExpiredReservations();

            var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
            Assert.Contains("檢查過期預約時發生錯誤", entry.Message);
            Assert.IsType<SqlException>(entry.Exception);
        }

        [Fact]
        public void 排隊補位失敗時_寫入Error等級並附上設備編號與例外()
        {
            var dbManager = BrokenDatabase();
            var logger = new CapturingLogger<QueueRepository>();
            var repository = new QueueRepository(dbManager, new EquipmentStateNotifier(dbManager), logger: logger);

            repository.ProcessEquipmentQueue(7);

            var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
            Assert.Contains("處理設備 7 排隊時發生錯誤", entry.Message);
            Assert.IsType<SqlException>(entry.Exception);
        }

        [Fact]
        public void 稽核紀錄寫入失敗時_寫入Error等級並附上例外_不中斷主要流程()
        {
            var logger = new CapturingLogger<AdminActionLogService>();
            var service = new AdminActionLogService(new AdminActionLogRepository(BrokenDatabase()), logger);

            service.LogForceEndUsage(adminUserId: 1, reservationId: 42);

            var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
            Assert.Contains("寫入管理者操作紀錄失敗", entry.Message);
            Assert.Contains("42", entry.Message);
            Assert.IsType<SqlException>(entry.Exception);
        }

        [Theory]
        [InlineData(typeof(ReservationRepository))]
        [InlineData(typeof(QueueRepository))]
        [InlineData(typeof(AdminActionLogService))]
        [InlineData(typeof(ReservationService))]
        public void 網站注入的是真正的Logger_不是不輸出的NullLogger(Type repositoryType)
        {
            // 建構子的 logger 參數有預設值 null；這裡確認網站 DI 有真的把 ILogger 傳進去。
            using var scope = _factory.Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService(repositoryType);
            var logger = repositoryType.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository);

            Assert.NotNull(logger);
            Assert.False(logger!.GetType().IsGenericType && logger.GetType().GetGenericTypeDefinition() == typeof(NullLogger<>),
                $"{repositoryType.Name} 拿到的是 NullLogger，錯誤不會寫進 log");
        }

        // 把寫進來的紀錄存起來，讓測試檢查等級、訊息與例外。
        private sealed class CapturingLogger<T> : ILogger<T>
        {
            public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                Entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }
}
