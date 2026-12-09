using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 驗證「查帳號不會再對 member 表執行 ALTER TABLE」。
    // 做法：在測試資料庫掛一個 DDL 觸發程序，只要有人改 member 表結構就記一筆，
    // 再呼叫帳號查詢幾次，最後確認一筆都沒有。
    [Collection("Database")]
    public class AccountSchemaTests
    {
        [Fact]
        public void 查詢帳號多次_不會對member表執行ALTER_TABLE()
        {
            using (var connection = new SqlConnection(TestDatabase.ConnectionString))
            {
                connection.Open();
                Execute(connection, @"
                    IF OBJECT_ID('dbo.TestDdlLog') IS NULL
                        CREATE TABLE dbo.TestDdlLog (Id INT IDENTITY PRIMARY KEY, ObjectName SYSNAME NULL, LoggedAt DATETIME2 DEFAULT SYSDATETIME());
                    DELETE FROM dbo.TestDdlLog;");
                Execute(connection, "IF EXISTS (SELECT 1 FROM sys.triggers WHERE name = 'trg_TestDdlLog' AND parent_class = 0) DROP TRIGGER trg_TestDdlLog ON DATABASE;");
                Execute(connection, @"
                    CREATE TRIGGER trg_TestDdlLog ON DATABASE FOR ALTER_TABLE AS
                    BEGIN
                        INSERT INTO dbo.TestDdlLog (ObjectName)
                        VALUES (EVENTDATA().value('(/EVENT_INSTANCE/ObjectName)[1]', 'SYSNAME'));
                    END");
            }

            try
            {
                var repository = new AccountRepository(new DBmanager(TestDatabase.ConnectionString));
                for (var i = 0; i < 3; i++)
                {
                    repository.GetAllAccounts();
                    repository.GetAccountByUserName("schema_test_nobody");
                }

                using var check = new SqlConnection(TestDatabase.ConnectionString);
                check.Open();
                using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.TestDdlLog WHERE ObjectName = 'member'", check);
                Assert.Equal(0, Convert.ToInt32(count.ExecuteScalar()));
            }
            finally
            {
                using var cleanup = new SqlConnection(TestDatabase.ConnectionString);
                cleanup.Open();
                Execute(cleanup, "IF EXISTS (SELECT 1 FROM sys.triggers WHERE name = 'trg_TestDdlLog' AND parent_class = 0) DROP TRIGGER trg_TestDdlLog ON DATABASE;");
            }
        }

        private static void Execute(SqlConnection connection, string sql)
        {
            using var command = new SqlCommand(sql, connection);
            command.ExecuteNonQuery();
        }
    }
}
