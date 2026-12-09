using DbUp;
using DbUp.Engine.Output;
using Microsoft.Data.SqlClient;
using System.Reflection;

namespace SmartCommunity.Web.Database
{
    // DatabaseMigrator：用 DbUp 依序執行 Database/Migrations 底下的 SQL 腳本。
    //
    // 為什麼需要：
    // 以前資料庫結構是在「處理請求的途中」補欄位（例如每次查帳號都檢查 member 表要不要 ALTER TABLE），
    // 不但拖慢請求，也沒辦法從空資料庫建出完整結構，CI 與新環境都只能靠備份還原。
    // 改成啟動時跑一次 migration：
    // - 已執行過的腳本記在資料庫的 dbo.SchemaVersions 表，不會重複執行。
    // - 空資料庫會從 0001_Baseline 建出完整結構。
    //
    // 之後要改資料庫結構：在 Database/Migrations 新增一份編號更大的 .sql 檔即可（會自動嵌入程式）。
    public static class DatabaseMigrator
    {
        public static void Migrate(string connectionString, ILogger? logger = null)
        {
            var upgrader = DeployChanges.To
                .SqlDatabase(connectionString)
                // 只取 Database/Migrations 底下的嵌入腳本，依檔名排序執行。
                .WithScriptsEmbeddedInAssembly(
                    Assembly.GetExecutingAssembly(),
                    name => name.Contains(".Database.Migrations.", StringComparison.Ordinal))
                // 每份腳本各自一個交易：某份失敗時只回復那一份，之前成功的保留。
                .WithTransactionPerScript()
                .LogTo(new MigrationLog(logger))
                .Build();

            var result = upgrader.PerformUpgrade();
            if (!result.Successful)
            {
                // 結構沒更新成功就不能繼續啟動，否則程式會用到不存在的欄位，錯誤更難追。
                throw new InvalidOperationException(
                    $"資料庫 migration 失敗（腳本：{result.ErrorScript?.Name}）", result.Error);
            }
        }

        // 正式資料庫的定序。新建資料庫時指定同一個定序，比對規則才會和正式環境一致：
        // 例如 email 比對不分大小寫、不分全形半形（忘記密碼的錯誤次數規則就依賴這一點）。
        // 不指定的話會用 SQL Server 執行個體的預設定序，CI 或其他機器可能不同。
        public const string ProductionCollation = "SQL_Latin1_General_CP1_CI_AS";

        // 確保資料庫存在（只給測試或全新環境使用；正式環境的資料庫一定已存在，不會被這裡改動）。
        public static void EnsureDatabaseExists(string connectionString)
        {
            EnsureDatabase.For.SqlDatabase(connectionString, ProductionCollation);
        }

        // 把 DbUp 的紀錄轉到 ASP.NET Core 的 ILogger；沒有 logger 時（例如測試）就不輸出。
        private sealed class MigrationLog : IUpgradeLog
        {
            private readonly ILogger? _logger;

            public MigrationLog(ILogger? logger)
            {
                _logger = logger;
            }

            public void LogTrace(string format, params object[] args) { }
            public void LogDebug(string format, params object[] args) { }
            public void LogInformation(string format, params object[] args) => _logger?.LogInformation(format, args);
            public void LogWarning(string format, params object[] args) => _logger?.LogWarning(format, args);
            public void LogError(string format, params object[] args) => _logger?.LogError(format, args);
            public void LogError(Exception ex, string format, params object[] args) => _logger?.LogError(ex, format, args);
        }
    }
}
