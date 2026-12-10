using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Database;

namespace SmartCommunity.Tests
{
    // 驗證資料庫 migration：
    // 1. 從空資料庫可以建出完整結構（CI、新環境都靠這個）。
    // 2. 重複執行不會出錯、也不會重跑已執行的腳本（網站每次啟動都會呼叫）。
    [Collection("Database")]
    public class MigrationTests
    {
        private static readonly string[] ExpectedTables =
        {
            "Equipment", "member", "Reservations", "WaitingQueue", "PasswordResetCodes", "AdminActionLogs", "Households", "Announcements", "AnnouncementTargets", "Parcels", "Bills"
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

        // 正式資料庫 dbo.SchemaVersions 已經記錄的腳本名稱（DbUp 用「嵌入資源名稱」判斷腳本跑過沒）。
        // 這些名稱一旦改變，正式資料庫會把所有腳本當成新的再跑一次，所以專案搬家、改名後也必須完全一樣。
        // 名稱由 csproj 的 LogicalName 固定；新增 migration 時把新名稱加到清單最後即可。
        private static readonly string[] AppliedScriptNames =
        {
            "sql.Database.Migrations.0001_Baseline.sql",
            "sql.Database.Migrations.0002_CleanLegacyEquipmentData.sql",
            "sql.Database.Migrations.0003_NormalizeMemberRole.sql",
            "sql.Database.Migrations.0004_AddMemberAuthVersion.sql",
            "sql.Database.Migrations.0005_AddMemberUniqueIndexes.sql",
            "sql.Database.Migrations.0006_AddHouseholds.sql",
            "sql.Database.Migrations.0007_AddAnnouncements.sql",
            "sql.Database.Migrations.0008_AddParcels.sql",
            "sql.Database.Migrations.0009_AddBills.sql"
        };

        [Fact]
        public void migration嵌入資源名稱_和正式資料庫已記錄的名稱完全相同()
        {
            var resourceNames = typeof(DatabaseMigrator).Assembly
                .GetManifestResourceNames()
                .Where(name => name.Contains(".Database.Migrations.", StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();

            // 已上線的腳本一份都不能改名或消失；之後新增的腳本也要沿用同一個前綴。
            Assert.Equal(AppliedScriptNames, resourceNames.Take(AppliedScriptNames.Length));
            Assert.All(resourceNames, name => Assert.StartsWith("sql.Database.Migrations.", name));
        }

        [Fact]
        public void 網站組件名稱維持sql_正式站用dotnet_sql_dll啟動()
        {
            Assert.Equal("sql", typeof(DatabaseMigrator).Assembly.GetName().Name);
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
