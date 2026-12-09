using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace SmartCommunity.SharedKernel.Data
{
    public class DBmanager
    {
        // DBmanager 現在只保留「建立連線」這個責任。
        // 舊版原本把大量 SQL 都放在這裡，但目前已逐步搬到各個 Repository。
        // 這樣之後要測試、重構或更換資料來源時，影響範圍會比較小。

        // 沒有任何設定時使用的預設連線（維持舊行為，正式站不需要改設定）。
        public const string DefaultConnectionString = "Data Source=(localdb)\\MSSQLLocalDB;Initial Catalog=sql_db_test;Integrated Security=True;Connect Timeout=30;Encrypt=False;TrustServerCertificate=True;";

        // 設定檔裡的鍵名：ConnectionStrings:Default。
        // 有設定就用設定值，例如自動化測試會指到獨立的測試資料庫，避免動到真實資料。
        // 正式帳密若改用 SQL 驗證，請放 appsettings.LocalSecrets.json 或環境變數，不要寫進 repo。
        public const string ConnectionStringName = "Default";

        private readonly string connStr;

        public DBmanager(IConfiguration configuration)
            : this(configuration.GetConnectionString(ConnectionStringName))
        {
        }

        // 給測試或工具程式直接指定連線字串使用。
        public DBmanager(string? connectionString)
        {
            connStr = string.IsNullOrWhiteSpace(connectionString)
                ? DefaultConnectionString
                : connectionString;
        }

        // 實際使用的連線字串（啟動時跑資料庫 migration 需要）。
        public string ConnectionString => connStr;

        // 提供 Repository 共用的 SQL 連線工廠。
        // 目前專案的資料存取都應該優先走 Repository，再由 Repository 透過這裡開連線。
        public SqlConnection CreateConnection()
        {
            return new SqlConnection(connStr);
        }
    }
}
