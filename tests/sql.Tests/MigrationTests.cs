using Microsoft.Data.SqlClient;
using sql.Database;

namespace sql.Tests
{
    // 驗證資料庫 migration：
    // 1. 從空資料庫可以建出完整結構（CI、新環境都靠這個）。
    // 2. 重複執行不會出錯、也不會重跑已執行的腳本（網站每次啟動都會呼叫）。
    [Collection("Database")]
    public class MigrationTests
    {
        private static readonly string[] ExpectedTables =
        {
            "Equipment", "member", "Reservations", "WaitingQueue", "PasswordResetCodes", "AdminActionLogs"
        };

        [Fact]
        public void 從空資料庫執行migration_會建出全部資料表_重複執行不會出錯()
        {
            // 用一個專屬的資料庫，每次都先刪掉重建，確保真的是「從空資料庫開始」。
            var builder = new SqlConnectionStringBuilder(TestDatabase.ConnectionString)
            {
                InitialCatalog = "sql_db_fresh_migration_tests"
            };
            var connectionString = builder.ConnectionString;
            TestDatabase.EnsureTestDatabaseName(connectionString);
            DropDatabase(connectionString);

            DatabaseMigrator.EnsureDatabaseExists(connectionString);
            DatabaseMigrator.Migrate(connectionString);
            var appliedAfterFirstRun = CountAppliedScripts(connectionString);

            DatabaseMigrator.Migrate(connectionString);

            using var connection = new SqlConnection(connectionString);
            connection.Open();
            foreach (var table in ExpectedTables)
            {
                using var command = new SqlCommand("SELECT OBJECT_ID(@Name, 'U')", connection);
                command.Parameters.AddWithValue("@Name", "dbo." + table);
                Assert.NotEqual(DBNull.Value, command.ExecuteScalar());
            }

            Assert.True(appliedAfterFirstRun >= 3, $"只執行了 {appliedAfterFirstRun} 份腳本");
            Assert.Equal(appliedAfterFirstRun, CountAppliedScripts(connectionString));
        }

        private static int CountAppliedScripts(string connectionString)
        {
            using var connection = new SqlConnection(connectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.SchemaVersions", connection);
            return Convert.ToInt32(command.ExecuteScalar());
        }

        private static void DropDatabase(string connectionString)
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            var databaseName = builder.InitialCatalog;
            builder.InitialCatalog = "master";
            SqlConnection.ClearAllPools();

            using var connection = new SqlConnection(builder.ConnectionString);
            connection.Open();
            using var command = new SqlCommand($@"
                IF DB_ID(N'{databaseName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{databaseName}];
                END", connection);
            command.ExecuteNonQuery();
        }
    }
}
