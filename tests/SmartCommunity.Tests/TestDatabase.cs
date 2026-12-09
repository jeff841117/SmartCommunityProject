using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Tests
{
    // 整合測試共用的資料庫工具。
    //
    // 重要：這些測試會「清空預約與排隊資料表」，所以只能連到專用的測試資料庫。
    // - 預設連到 LocalDB 的 sql_db_migration_tests：第一次使用時自動建立資料庫，並用網站同一套 migration 腳本建出結構
    //   （不再需要從正式資料庫備份還原；CI 也是用同樣方式從空資料庫開始）
    // - 可用環境變數 SQL_TEST_CONNECTION 改連其他測試庫
    // - 資料庫名稱不是以 _tests 結尾就直接拒絕執行，避免誤刪正式資料（正式資料庫叫 sql_db_test）
    public static class TestDatabase
    {
        public const string DefaultConnectionString =
            "Data Source=(localdb)\\MSSQLLocalDB;Initial Catalog=sql_db_migration_tests;Integrated Security=True;Connect Timeout=30;Encrypt=False;TrustServerCertificate=True;Max Pool Size=200;";

        // 整個測試執行只做一次：建立資料庫（若不存在）並執行 migration。
        private static readonly Lazy<string> PreparedConnectionString = new(() =>
        {
            var connectionString = ResolveConnectionString();
            SmartCommunity.Web.Database.DatabaseMigrator.EnsureDatabaseExists(connectionString);
            SmartCommunity.Web.Database.DatabaseMigrator.Migrate(connectionString);
            return connectionString;
        });

        public static string ConnectionString => PreparedConnectionString.Value;

        private static string ResolveConnectionString()
        {
            var fromEnvironment = Environment.GetEnvironmentVariable("SQL_TEST_CONNECTION");
            var connectionString = string.IsNullOrWhiteSpace(fromEnvironment) ? DefaultConnectionString : fromEnvironment;
            EnsureTestDatabaseName(connectionString);
            return connectionString;
        }

        // 資料庫名稱必須以 _tests 結尾，否則拒絕執行，避免測試清空真實資料。
        public static void EnsureTestDatabaseName(string connectionString)
        {
            var databaseName = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
            if (!databaseName.EndsWith("_tests", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"測試只能連到名稱以 _tests 結尾的資料庫，目前是「{databaseName}」。為了保護真實資料，已停止執行。");
            }
        }

        // 依照網站 DI 的組合方式，手動建立一組 repository。
        // 每個並行請求各建立一組，模擬「每個 HTTP 請求一個 scope」。
        public static (ReservationRepository Reservations, QueueRepository Queues) CreateRepositories()
        {
            var dbManager = new DBmanager(ConnectionString);
            var notifier = new EquipmentStateNotifier(dbManager);
            var queueRepository = new QueueRepository(dbManager, notifier);
            var coordinator = new QueueProcessingCoordinator(queueRepository);
            var reservationRepository = new ReservationRepository(dbManager, notifier, coordinator);
            return (reservationRepository, queueRepository);
        }

        // 清掉預約與排隊資料，並建立一台全天開放、指定名額的測試設備，回傳設備編號。
        public static byte ResetAndCreateEquipment(byte maxUsers, short availableMinutes = 60)
        {
            using var connection = new SqlConnection(ConnectionString);
            connection.Open();

            Execute(connection, "DELETE FROM WaitingQueue; DELETE FROM Reservations;");
            Execute(connection, "DELETE FROM Equipment WHERE equipmentName LIKE N'並行測試設備%';");
            ReseedEquipmentIdentity(connection);

            using var insert = new SqlCommand(@"
                INSERT INTO Equipment (equipmentName, maxUsers, availableTime, openTime, closeTime, IsEnabled, EquipmentCategory)
                OUTPUT INSERTED.id
                VALUES (N'並行測試設備', @maxUsers, @availableTime, '00:00:00', '23:59:59', 1, N'場館');", connection);
            insert.Parameters.AddWithValue("@maxUsers", maxUsers);
            insert.Parameters.AddWithValue("@availableTime", availableMinutes);
            return Convert.ToByte(insert.ExecuteScalar());
        }

        // 設備編號是 tinyint（最大 255），測試每次建立、刪除設備都會用掉編號，跑久了就會用完。
        // 刪掉測試設備後，把流水號重設回目前最大的編號，下一台就從「最大值 + 1」接著用。
        // 只在測試資料庫執行（連線字串已由 EnsureTestDatabaseName 把關）。
        //
        // 注意 SQL Server 的特別規則（已實測）：資料表建立後「從來沒新增過資料」時，RESEED n 之後下一筆是 n，而不是 n + 1。
        // CI 每次都是全新資料庫，這時若重設成 0，第一台設備會拿到編號 0。
        // 所以只在「曾經新增過資料」（sys.identity_columns.last_value 不是 NULL），
        // 而且目前流水號比最大編號大（中間有被刪掉的）時才重設。
        public static void ReseedEquipmentIdentity(SqlConnection connection)
        {
            Execute(connection, @"
                DECLARE @lastValue INT = CAST((SELECT last_value FROM sys.identity_columns
                                               WHERE object_id = OBJECT_ID('dbo.Equipment')) AS INT);
                DECLARE @maxId INT = ISNULL((SELECT MAX(id) FROM Equipment), 0);
                IF @lastValue IS NOT NULL AND @lastValue > @maxId
                    DBCC CHECKIDENT ('Equipment', RESEED, @maxId) WITH NO_INFOMSGS;");
        }

        public static int Scalar(string sql, byte equipmentId)
        {
            using var connection = new SqlConnection(ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            return Convert.ToInt32(command.ExecuteScalar());
        }

        public static void Execute(string sql, byte equipmentId)
        {
            using var connection = new SqlConnection(ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.ExecuteNonQuery();
        }

        private static void Execute(SqlConnection connection, string sql)
        {
            using var command = new SqlCommand(sql, connection);
            command.ExecuteNonQuery();
        }

        // 讓多個工作「同一時間」一起開始，盡量製造真正的同時請求。
        public static async Task<T[]> RunConcurrently<T>(int count, Func<int, T> action)
        {
            using var startSignal = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, count)
                .Select(index => Task.Factory.StartNew(() =>
                {
                    startSignal.Wait();
                    return action(index);
                }, TaskCreationOptions.LongRunning))
                .ToArray();

            startSignal.Set();
            return await Task.WhenAll(tasks);
        }
    }
}
