using SmartCommunity.SharedKernel.Data;
using SmartCommunity.SharedKernel.Time;
using System.Text;
using Dapper;

namespace SmartCommunity.SharedKernel.Audit
{
    // 管理者操作紀錄 Repository 的責任很單純：
    // 1. 寫入操作紀錄
    // 2. 依篩選條件查詢操作紀錄
    // 3. 提供匯出用的資料清單
    //
    // 已改用 Dapper：
    // - 查詢結果依「欄位名稱 = 屬性名稱」自動轉成 AdminActionLogListItem；
    //   ActionTypeText / TargetTypeText 不在資料表裡，查完再用 AdminActionLogDisplayHelper 補上（見 FillDisplayText）。
    // - 篩選參數用 DynamicParameters 依條件加入，和 BuildWhereClause 一一對應；新增篩選條件時兩邊要一起改。
    public class AdminActionLogRepository
    {
        private readonly DBmanager _dbManager;

        private readonly TaiwanClock _clock;

        public AdminActionLogRepository(DBmanager dbManager, TaiwanClock? clock = null)
        {
            _clock = clock ?? TaiwanClock.System;   // 台灣時間來源（見 Services/TaiwanClock.cs）
            _dbManager = dbManager;
        }

        public void CreateLog(AdminActionLogEntry entry)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                INSERT INTO AdminActionLogs
                (
                    AdminUserId,
                    ActionType,
                    TargetType,
                    TargetId,
                    Reason,
                    CreatedAt
                )
                VALUES
                (
                    @AdminUserId,
                    @ActionType,
                    @TargetType,
                    @TargetId,
                    @Reason,
                    @CreatedAt
                )",
                new
                {
                    entry.AdminUserId,
                    entry.ActionType,
                    entry.TargetType,
                    entry.TargetId,
                    // 空白原因存成 NULL（Dapper 會把 null 轉成資料庫的 NULL）。
                    Reason = string.IsNullOrWhiteSpace(entry.Reason) ? null : entry.Reason,
                    CreatedAt = _clock.Now
                });
        }

        public AdminActionLogQueryResult GetLogs(AdminActionLogFilter filter)
        {
            var normalizedFilter = NormalizeFilter(filter);
            var whereClause = BuildWhereClause(normalizedFilter);
            var parameters = BuildFilterParameters(normalizedFilter);

            using var connection = _dbManager.CreateConnection();
            connection.Open(); // 總數與資料兩個查詢共用同一條連線

            var totalCount = connection.ExecuteScalar<int>($@"
                SELECT COUNT(1)
                FROM AdminActionLogs l
                LEFT JOIN member m ON l.AdminUserId = m.id
                {whereClause}", parameters);

            var logs = connection.Query<AdminActionLogListItem>(BuildPagedQuery(whereClause), parameters).ToList();

            return new AdminActionLogQueryResult
            {
                Items = FillDisplayText(logs),
                TotalCount = totalCount,
                Page = normalizedFilter.Page,
                PageSize = normalizedFilter.PageSize
            };
        }

        public List<AdminActionLogListItem> ExportLogs(AdminActionLogFilter filter, int maxRows = 1000)
        {
            var normalizedFilter = NormalizeFilter(filter);
            var whereClause = BuildWhereClause(normalizedFilter);

            using var connection = _dbManager.CreateConnection();
            var logs = connection.Query<AdminActionLogListItem>(
                BuildExportQuery(whereClause, maxRows),
                BuildFilterParameters(normalizedFilter, includePaging: false)).ToList();

            return FillDisplayText(logs);
        }

        private static AdminActionLogFilterInternal NormalizeFilter(AdminActionLogFilter filter)
        {
            return new AdminActionLogFilterInternal
            {
                AdminKeyword = filter.AdminKeyword?.Trim(),
                ActionType = filter.ActionType > 0 ? filter.ActionType : null,
                TargetType = filter.TargetType > 0 ? filter.TargetType : null,
                Keyword = filter.Keyword?.Trim(),
                StartDate = filter.StartDate?.Date,
                EndDate = filter.EndDate?.Date,
                Page = filter.Page <= 0 ? 1 : filter.Page,
                PageSize = filter.PageSize <= 0 ? 20 : Math.Min(filter.PageSize, 100)
            };
        }

        private static string BuildWhereClause(AdminActionLogFilterInternal filter)
        {
            var sql = new StringBuilder("WHERE 1 = 1");

            if (!string.IsNullOrWhiteSpace(filter.AdminKeyword))
            {
                sql.Append(@"
                  AND
                  (
                      m.userName LIKE @AdminKeyword
                      OR CONVERT(NVARCHAR(20), l.AdminUserId) LIKE @AdminKeyword
                  )");
            }

            if (filter.ActionType.HasValue)
            {
                sql.Append(@"
                  AND l.ActionType = @ActionType");
            }

            if (filter.TargetType.HasValue)
            {
                sql.Append(@"
                  AND l.TargetType = @TargetType");
            }

            if (!string.IsNullOrWhiteSpace(filter.Keyword))
            {
                sql.Append(@"
                  AND
                  (
                      ISNULL(l.Reason, '') LIKE @Keyword
                      OR CONVERT(NVARCHAR(20), l.TargetId) LIKE @Keyword
                  )");
            }

            if (filter.StartDate.HasValue)
            {
                sql.Append(@"
                  AND l.CreatedAt >= @StartDate");
            }

            if (filter.EndDate.HasValue)
            {
                sql.Append(@"
                  AND l.CreatedAt < @EndExclusive");
            }

            return sql.ToString();
        }

        // 管理員名稱備援說明（兩個查詢共用）：
        // member.userName 是 VARCHAR，ISNULL 會沿用第一個參數的型別，把「管理員#」轉成 VARCHAR，
        // 在非中文定序的資料庫上會變成「???#」。改用 COALESCE（結果取較高的 NVARCHAR 型別）並加 N 前綴保留中文。
        private static string BuildPagedQuery(string whereClause)
        {
            return $@"
                SELECT
                    l.Id,
                    l.AdminUserId,
                    COALESCE(m.userName, CONCAT(N'管理員#', l.AdminUserId)) AS AdminUserName,
                    l.ActionType,
                    l.TargetType,
                    l.TargetId,
                    l.Reason,
                    l.CreatedAt
                FROM AdminActionLogs l
                LEFT JOIN member m ON l.AdminUserId = m.id
                {whereClause}
                ORDER BY l.CreatedAt DESC, l.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";
        }

        private static string BuildExportQuery(string whereClause, int maxRows)
        {
            return $@"
                SELECT TOP ({maxRows})
                    l.Id,
                    l.AdminUserId,
                    COALESCE(m.userName, CONCAT(N'管理員#', l.AdminUserId)) AS AdminUserName,
                    l.ActionType,
                    l.TargetType,
                    l.TargetId,
                    l.Reason,
                    l.CreatedAt
                FROM AdminActionLogs l
                LEFT JOIN member m ON l.AdminUserId = m.id
                {whereClause}
                ORDER BY l.CreatedAt DESC, l.Id DESC";
        }

        // 篩選參數：只加入 BuildWhereClause 有用到的參數，兩邊條件要保持一致。
        private static DynamicParameters BuildFilterParameters(
            AdminActionLogFilterInternal filter,
            bool includePaging = true)
        {
            var parameters = new DynamicParameters();

            if (!string.IsNullOrWhiteSpace(filter.AdminKeyword))
            {
                parameters.Add("AdminKeyword", $"%{filter.AdminKeyword}%");
            }

            if (filter.ActionType.HasValue)
            {
                parameters.Add("ActionType", filter.ActionType.Value);
            }

            if (filter.TargetType.HasValue)
            {
                parameters.Add("TargetType", filter.TargetType.Value);
            }

            if (!string.IsNullOrWhiteSpace(filter.Keyword))
            {
                parameters.Add("Keyword", $"%{filter.Keyword}%");
            }

            if (filter.StartDate.HasValue)
            {
                parameters.Add("StartDate", filter.StartDate.Value);
            }

            if (filter.EndDate.HasValue)
            {
                parameters.Add("EndExclusive", filter.EndDate.Value.AddDays(1));
            }

            if (includePaging)
            {
                parameters.Add("Offset", (filter.Page - 1) * filter.PageSize);
                parameters.Add("PageSize", filter.PageSize);
            }

            return parameters;
        }

        // 操作類型、目標類型的中文說明不存在資料表，查完後在這裡補上。
        private static List<AdminActionLogListItem> FillDisplayText(List<AdminActionLogListItem> logs)
        {
            foreach (var log in logs)
            {
                log.ActionTypeText = AdminActionLogDisplayHelper.GetActionTypeText(log.ActionType);
                log.TargetTypeText = AdminActionLogDisplayHelper.GetTargetTypeText(log.TargetType);
            }

            return logs;
        }

        private sealed class AdminActionLogFilterInternal
        {
            public string? AdminKeyword { get; set; }
            public int? ActionType { get; set; }
            public int? TargetType { get; set; }
            public string? Keyword { get; set; }
            public DateTime? StartDate { get; set; }
            public DateTime? EndDate { get; set; }
            public int Page { get; set; }
            public int PageSize { get; set; }
        }
    }
}
