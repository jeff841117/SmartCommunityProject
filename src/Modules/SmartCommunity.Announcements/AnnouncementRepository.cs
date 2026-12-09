using System.Data;
using Dapper;

namespace SmartCommunity.Announcements
{
    // AnnouncementRepository：Announcements 與 AnnouncementTargets 兩個資料表的讀寫。
    //
    // 「現在」一律由呼叫端（AnnouncementService）傳進來，不在這裡取時間：
    // 測試可以指定「現在是明天」，就能驗證排程上架，不用真的等。
    //
    // 寫入的共同原則：把目前狀態寫進 UPDATE 的 WHERE（例如 IsWithdrawn = 0），
    // 兩位管理員同時「修改」與「下架」時，後到的一方影響 0 筆，由 AnnouncementService 換成中文訊息。
    public class AnnouncementRepository
    {
        private const string ItemSelect = @"
            SELECT a.Id, a.Title, a.Content, a.Category, a.IsPinned, a.PublishAt, a.ExpireAt,
                   a.IsWithdrawn, a.WithdrawnAt, a.CreatedAt
            FROM Announcements a";

        // 住戶看得到的條件：沒有手動下架、已到上架時間、還沒到下架時間，而且對象是全體或包含這一棟。
        // @Building 是 NULL（帳號沒有綁定戶別）時，第二個 EXISTS 一定不成立，只剩「全體」公告。
        private const string ResidentVisibleWhere = @"
            a.IsWithdrawn = 0 AND a.PublishAt <= @Now AND (a.ExpireAt IS NULL OR a.ExpireAt > @Now)
            AND (NOT EXISTS (SELECT 1 FROM AnnouncementTargets t WHERE t.AnnouncementId = a.Id)
                 OR EXISTS (SELECT 1 FROM AnnouncementTargets t WHERE t.AnnouncementId = a.Id AND t.Building = @Building))";

        private readonly DBmanager _dbManager;

        public AnnouncementRepository(DBmanager dbManager)
        {
            _dbManager = dbManager;
        }

        // ── 後台 ──

        public PagedResult<AnnouncementItem> GetAnnouncements(AnnouncementFilter filter, DateTime now)
        {
            var where = new List<string>();
            var parameters = new DynamicParameters();
            parameters.Add("Now", now);

            switch (filter.Status)
            {
                case AnnouncementStatuses.Scheduled:
                    where.Add("a.IsWithdrawn = 0 AND a.PublishAt > @Now");
                    break;
                case AnnouncementStatuses.Active:
                    where.Add("a.IsWithdrawn = 0 AND a.PublishAt <= @Now AND (a.ExpireAt IS NULL OR a.ExpireAt > @Now)");
                    break;
                case AnnouncementStatuses.Ended:
                    where.Add("(a.IsWithdrawn = 1 OR (a.ExpireAt IS NOT NULL AND a.ExpireAt <= @Now))");
                    break;
            }

            if (!string.IsNullOrWhiteSpace(filter.Keyword))
            {
                // LIKE 的萬用字元先跳脫，輸入 % 或 _ 時照字面比對。
                where.Add(@"(a.Title LIKE @Keyword ESCAPE '\' OR a.Content LIKE @Keyword ESCAPE '\')");
                parameters.Add("Keyword", "%" + EscapeLike(filter.Keyword.Trim()) + "%");
            }

            var whereClause = where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", where);

            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var total = connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM Announcements a {whereClause}", parameters);

            parameters.Add("Offset", (filter.Page - 1) * filter.PageSize);
            parameters.Add("PageSize", filter.PageSize);
            var items = connection.Query<AnnouncementItem>($@"
                {ItemSelect}
                {whereClause}
                ORDER BY a.PublishAt DESC, a.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", parameters).ToList();

            FillBuildings(connection, items, item => item.Id, (item, buildings) => item.Buildings = buildings);

            return new PagedResult<AnnouncementItem> { Items = items, TotalCount = total, Page = filter.Page, PageSize = filter.PageSize };
        }

        public AnnouncementItem? GetAnnouncement(int id)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            var item = connection.QuerySingleOrDefault<AnnouncementItem>($"{ItemSelect} WHERE a.Id = @Id", new { Id = id });
            if (item is not null)
            {
                FillBuildings(connection, new[] { item }, i => i.Id, (i, buildings) => i.Buildings = buildings);
            }

            return item;
        }

        // 新增公告與發送棟別，同一個交易：不會出現「公告建好了、對象沒寫進去」而變成全體公告。
        public int Create(NormalizedAnnouncement input, int createdBy, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);

            var id = connection.ExecuteScalar<int>(@"
                INSERT INTO Announcements(Title, Content, Category, IsPinned, PublishAt, ExpireAt, CreatedBy, CreatedAt)
                OUTPUT INSERTED.Id
                VALUES(@Title, @Content, @Category, @IsPinned, @PublishAt, @ExpireAt, @CreatedBy, @Now)",
                new { input.Title, input.Content, input.Category, input.IsPinned, input.PublishAt, input.ExpireAt, CreatedBy = createdBy, Now = now },
                transaction);

            InsertTargets(connection, transaction, id, input.Buildings);
            transaction.Commit();
            return id;
        }

        // 修改：只有還沒下架的公告可以改（WHERE IsWithdrawn = 0）。回傳 false 代表找不到或已下架。
        public bool Update(int id, NormalizedAnnouncement input, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);

            var updated = connection.Execute(@"
                UPDATE Announcements
                SET Title = @Title, Content = @Content, Category = @Category, IsPinned = @IsPinned,
                    PublishAt = @PublishAt, ExpireAt = @ExpireAt, UpdatedAt = @Now
                WHERE Id = @Id AND IsWithdrawn = 0",
                new { Id = id, input.Title, input.Content, input.Category, input.IsPinned, input.PublishAt, input.ExpireAt, Now = now },
                transaction);
            if (updated != 1)
            {
                transaction.Rollback();
                return false;
            }

            connection.Execute("DELETE FROM AnnouncementTargets WHERE AnnouncementId = @Id", new { Id = id }, transaction);
            InsertTargets(connection, transaction, id, input.Buildings);
            transaction.Commit();
            return true;
        }

        // 手動下架（軟刪除）。回傳 false 代表找不到或早已下架。
        public bool Withdraw(int id, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE Announcements SET IsWithdrawn = 1, WithdrawnAt = @Now, UpdatedAt = @Now
                WHERE Id = @Id AND IsWithdrawn = 0",
                new { Id = id, Now = now }) == 1;
        }

        // ── 前台 ──

        // 住戶看得到的公告：置頂在最前面，其餘依上架時間新到舊。
        public PagedResult<ResidentAnnouncement> GetVisibleAnnouncements(string? building, DateTime now, int page, int pageSize)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            var parameters = new { Building = building, Now = now, Offset = (page - 1) * pageSize, PageSize = pageSize };

            var total = connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM Announcements a WHERE {ResidentVisibleWhere}", parameters);
            var items = connection.Query<ResidentAnnouncement>($@"
                SELECT a.Id, a.Title, a.Content, a.Category, a.IsPinned, a.PublishAt
                FROM Announcements a
                WHERE {ResidentVisibleWhere}
                ORDER BY a.IsPinned DESC, a.PublishAt DESC, a.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", parameters).ToList();

            FillBuildings(connection, items, item => item.Id, (item, buildings) => item.Buildings = buildings);
            return new PagedResult<ResidentAnnouncement> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
        }

        // 首頁醒目提示：住戶看得到的緊急公告（最多 3 則，最新的在前）。
        public List<ResidentAnnouncement> GetVisibleEmergencies(string? building, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            var items = connection.Query<ResidentAnnouncement>($@"
                SELECT TOP 3 a.Id, a.Title, a.Content, a.Category, a.IsPinned, a.PublishAt
                FROM Announcements a
                WHERE {ResidentVisibleWhere} AND a.Category = @Emergency
                ORDER BY a.PublishAt DESC, a.Id DESC",
                new { Building = building, Now = now, Emergency = AnnouncementCategories.Emergency }).ToList();

            FillBuildings(connection, items, item => item.Id, (item, buildings) => item.Buildings = buildings);
            return items;
        }

        // ── 共用 ──

        private static void InsertTargets(IDbConnection connection, IDbTransaction transaction, int announcementId, IReadOnlyList<string> buildings)
        {
            foreach (var building in buildings)
            {
                connection.Execute(
                    "INSERT INTO AnnouncementTargets(AnnouncementId, Building) VALUES(@AnnouncementId, @Building)",
                    new { AnnouncementId = announcementId, Building = building }, transaction);
            }
        }

        // 一次查出多則公告的發送棟別（避免每則各查一次）。
        private static void FillBuildings<T>(IDbConnection connection, IReadOnlyCollection<T> items, Func<T, int> getId, Action<T, List<string>> setBuildings)
        {
            if (items.Count == 0)
            {
                return;
            }

            var lookup = connection.Query<(int AnnouncementId, string Building)>(
                    "SELECT AnnouncementId, Building FROM AnnouncementTargets WHERE AnnouncementId IN @Ids ORDER BY Building",
                    new { Ids = items.Select(getId).ToArray() })
                .ToLookup(row => row.AnnouncementId, row => row.Building);

            foreach (var item in items)
            {
                setBuildings(item, lookup[getId(item)].ToList());
            }
        }

        private static string EscapeLike(string value) =>
            value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[");
    }

    // 已通過驗證、整理好的公告內容（AnnouncementService 產生，交給 Repository 寫入）。
    public sealed record NormalizedAnnouncement(
        string Title, string Content, int Category, bool IsPinned, DateTime PublishAt, DateTime? ExpireAt, IReadOnlyList<string> Buildings);
}
