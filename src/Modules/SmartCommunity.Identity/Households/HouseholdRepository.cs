using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SmartCommunity.SharedKernel.Households;

namespace SmartCommunity.Identity.Households
{
    // HouseholdRepository：Households 資料表與 member 的戶別欄位（HouseholdId、IsHouseholdHead）的讀寫。
    //
    // 寫入的共同原則（和第 1 階段的預約一樣）：把「目前狀態」寫進 UPDATE 的 WHERE 條件，
    // 例如加入成員時要求 HouseholdId IS NULL。兩位管理員同時操作時，只有一位會真的更新到資料，
    // 另一位拿到「影響 0 筆」，由 HouseholdService 換成中文訊息，不會出現一個帳號同時屬於兩戶。
    //
    // 之後要加欄位（例如戶別備註）：改 0006 之後的新 migration，再把欄位補進這裡的 SELECT / INSERT / UPDATE。
    public class HouseholdRepository
    {
        // 列表與詳細資料共用的欄位。成員數與戶長用 OUTER APPLY 一次查出，避免每一列再查一次資料庫。
        private const string ListSelect = @"
            SELECT h.Id, h.Building, h.Floor, h.Unit, h.IsActive, h.CreatedAt,
                   ISNULL(mc.MemberCount, 0) AS MemberCount, hd.HeadUserName
            FROM Households h
            OUTER APPLY (SELECT COUNT(*) AS MemberCount FROM member m WHERE m.HouseholdId = h.Id) mc
            OUTER APPLY (SELECT TOP 1 m.userName AS HeadUserName FROM member m
                         WHERE m.HouseholdId = h.Id AND m.IsHouseholdHead = 1) hd";

        // 排序：棟別 → 樓層 → 門牌。
        // 地下樓層（B1、B2…）排在地上樓層前面；同一類再先比長度後比文字，讓 2F 排在 10F 前面、B1 排在 B10 前面。
        private const string NaturalOrder =
            "ORDER BY h.Building, CASE WHEN h.Floor LIKE 'B%' THEN 0 ELSE 1 END, LEN(h.Floor), h.Floor, LEN(h.Unit), h.Unit";

        private readonly DBmanager _dbManager;
        private readonly TaiwanClock _clock;

        public HouseholdRepository(DBmanager dbManager, TaiwanClock? clock = null)
        {
            _dbManager = dbManager;
            _clock = clock ?? TaiwanClock.System;
        }

        public HouseholdQueryResult GetHouseholds(HouseholdFilter filter)
        {
            var where = new List<string>();
            var parameters = new DynamicParameters();

            if (!string.IsNullOrWhiteSpace(filter.Building))
            {
                where.Add("h.Building = @Building");
                parameters.Add("Building", filter.Building.Trim());
            }

            if (!string.IsNullOrWhiteSpace(filter.Keyword))
            {
                // 樓層、門牌或成員帳號部分相符。LIKE 的萬用字元先跳脫，輸入 % 或 _ 時照字面比對。
                where.Add(@"(h.Floor LIKE @Keyword ESCAPE '\' OR h.Unit LIKE @Keyword ESCAPE '\'
                             OR EXISTS (SELECT 1 FROM member k WHERE k.HouseholdId = h.Id AND k.userName LIKE @Keyword ESCAPE '\'))");
                parameters.Add("Keyword", "%" + EscapeLike(filter.Keyword.Trim()) + "%");
            }

            if (filter.Status == "active" || filter.Status == "inactive")
            {
                where.Add("h.IsActive = @IsActive");
                parameters.Add("IsActive", filter.Status == "active");
            }

            if (filter.Occupancy == "occupied")
            {
                where.Add("ISNULL(mc.MemberCount, 0) > 0");
            }
            else if (filter.Occupancy == "empty")
            {
                where.Add("ISNULL(mc.MemberCount, 0) = 0");
            }

            var whereClause = where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", where);

            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var totalCount = connection.ExecuteScalar<int>($@"
                SELECT COUNT(*) FROM Households h
                OUTER APPLY (SELECT COUNT(*) AS MemberCount FROM member m WHERE m.HouseholdId = h.Id) mc
                {whereClause}", parameters);

            parameters.Add("Offset", (filter.Page - 1) * filter.PageSize);
            parameters.Add("PageSize", filter.PageSize);
            var items = connection.Query<HouseholdListItem>($@"
                {ListSelect}
                {whereClause}
                {NaturalOrder}
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", parameters).ToList();

            return new HouseholdQueryResult
            {
                Items = items,
                TotalCount = totalCount,
                Page = filter.Page,
                PageSize = filter.PageSize
            };
        }

        // 篩選下拉選單用：目前有哪些棟別。
        public List<string> GetBuildings()
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Query<string>("SELECT DISTINCT Building FROM Households ORDER BY Building").ToList();
        }

        public HouseholdDetail? GetDetail(int householdId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var detail = connection.QuerySingleOrDefault<HouseholdDetail>(
                "SELECT Id, Building, Floor, Unit, IsActive FROM Households WHERE Id = @Id",
                new { Id = householdId });
            if (detail == null)
            {
                return null;
            }

            detail.Members = GetMembers(connection, householdId);
            return detail;
        }

        // 依編號查多戶（包含已停用的戶），給 IHouseholdDirectory.GetHouseholds 使用。
        public List<HouseholdSummary> GetSummaries(IReadOnlyCollection<int> householdIds)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Query<HouseholdSummary>(
                "SELECT Id, Building, Floor, Unit FROM Households WHERE Id IN @Ids",
                new { Ids = householdIds.Distinct().ToArray() }).ToList();
        }

        public HouseholdSummary? GetSummary(int householdId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QuerySingleOrDefault<HouseholdSummary>(
                "SELECT Id, Building, Floor, Unit FROM Households WHERE Id = @Id",
                new { Id = householdId });
        }

        // 新增戶別，回傳新編號。門牌重複時丟 DuplicateHouseholdAddressException（由唯一索引判斷，兩人同時新增也只會成功一筆）。
        public int Create(string building, string floor, string unit)
        {
            using var connection = _dbManager.CreateConnection();
            try
            {
                return connection.ExecuteScalar<int>(@"
                    INSERT INTO Households (Building, Floor, Unit, IsActive, CreatedAt)
                    OUTPUT INSERTED.Id
                    VALUES (@Building, @Floor, @Unit, 1, @Now)",
                    new { Building = building, Floor = floor, Unit = unit, Now = _clock.Now });
            }
            catch (SqlException ex) when (IsDuplicateKey(ex))
            {
                throw new DuplicateHouseholdAddressException();
            }
        }

        // 修改門牌，回傳影響筆數（0 代表找不到這一戶）。
        public int Update(int householdId, string building, string floor, string unit)
        {
            using var connection = _dbManager.CreateConnection();
            try
            {
                return connection.Execute(@"
                    UPDATE Households
                    SET Building = @Building, Floor = @Floor, Unit = @Unit, UpdatedAt = @Now
                    WHERE Id = @Id",
                    new { Id = householdId, Building = building, Floor = floor, Unit = unit, Now = _clock.Now });
            }
            catch (SqlException ex) when (IsDuplicateKey(ex))
            {
                throw new DuplicateHouseholdAddressException();
            }
        }

        // 停用：條件包含「沒有任何成員」。
        // 和 AddMember 同時發生時：這個 UPDATE 會先鎖住這一筆戶別，AddMember 檢查戶別時也加了更新鎖（UPDLOCK），
        // 兩邊會排隊執行，後執行的一方影響 0 筆，不會出現「已停用但有成員」。
        public int Deactivate(int householdId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE Households SET IsActive = 0, UpdatedAt = @Now
                WHERE Id = @Id AND IsActive = 1
                  AND NOT EXISTS (SELECT 1 FROM member WHERE HouseholdId = @Id)",
                new { Id = householdId, Now = _clock.Now });
        }

        public int Activate(int householdId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE Households SET IsActive = 1, UpdatedAt = @Now
                WHERE Id = @Id AND IsActive = 0",
                new { Id = householdId, Now = _clock.Now });
        }

        // 依帳號名稱找帳號（加入成員用），連同目前所屬戶別。
        public AccountHouseholdRow? FindAccount(string userName)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QuerySingleOrDefault<AccountHouseholdRow>(
                "SELECT id AS UserId, userName AS UserName, isActive AS IsActive, HouseholdId FROM member WHERE userName = @UserName",
                new { UserName = userName });
        }

        public AccountHouseholdRow? FindAccount(int userId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QuerySingleOrDefault<AccountHouseholdRow>(
                "SELECT id AS UserId, userName AS UserName, isActive AS IsActive, HouseholdId FROM member WHERE id = @UserId",
                new { UserId = userId });
        }

        // 加入成員：只有「目前沒有戶別」的帳號、而且這一戶仍是啟用中，才會更新。回傳影響筆數。
        // 檢查戶別時加 UPDLOCK, HOLDLOCK：鎖住這一筆戶別到這個語句結束，和 Deactivate 排隊（見 Deactivate 的說明）。
        public int AddMember(int householdId, int userId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE member SET HouseholdId = @HouseholdId, IsHouseholdHead = 0
                WHERE id = @UserId AND HouseholdId IS NULL
                  AND EXISTS (SELECT 1 FROM Households WITH (UPDLOCK, HOLDLOCK) WHERE Id = @HouseholdId AND IsActive = 1)",
                new { HouseholdId = householdId, UserId = userId });
        }

        // 移出成員：只有目前確實屬於這一戶才會更新；戶長被移出時一併取消戶長身分。
        public int RemoveMember(int householdId, int userId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0
                WHERE id = @UserId AND HouseholdId = @HouseholdId",
                new { HouseholdId = householdId, UserId = userId });
        }

        // 指定戶長：同一個交易裡先取消原戶長、再設定新戶長。
        // 先對這一戶加更新鎖（UPDLOCK），同一戶的兩個指定請求會排隊執行，不會互相打架；
        // 資料庫的篩選式唯一索引（每戶最多一位戶長）是最後一道防線。
        // 回傳 false 代表這個帳號不是這一戶的成員。
        public bool SetHead(int householdId, int userId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);

            connection.Execute(
                "SELECT Id FROM Households WITH (UPDLOCK, HOLDLOCK) WHERE Id = @HouseholdId",
                new { HouseholdId = householdId }, transaction);

            // 確認是成員時也鎖住這位成員（到交易結束），另一位管理員同時把他移出時會排在後面，
            // 不會發生「確認是成員 → 被移出 → 清掉原戶長卻設定不到新戶長」。
            var isMember = connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM member WITH (UPDLOCK, HOLDLOCK) WHERE id = @UserId AND HouseholdId = @HouseholdId",
                new { HouseholdId = householdId, UserId = userId }, transaction) == 1;
            if (!isMember)
            {
                transaction.Rollback();
                return false;
            }

            connection.Execute(@"
                UPDATE member SET IsHouseholdHead = 0
                WHERE HouseholdId = @HouseholdId AND IsHouseholdHead = 1 AND id <> @UserId;",
                new { HouseholdId = householdId, UserId = userId }, transaction);

            // 雙重保險：設定新戶長若沒有更新到任何一筆，整筆交易取消（原戶長不會被清掉），回報失敗。
            var updated = connection.Execute(@"
                UPDATE member SET IsHouseholdHead = 1
                WHERE id = @UserId AND HouseholdId = @HouseholdId;",
                new { HouseholdId = householdId, UserId = userId }, transaction);
            if (updated != 1)
            {
                transaction.Rollback();
                return false;
            }

            transaction.Commit();
            return true;
        }

        public HouseholdSummary? GetHouseholdOfUser(int userId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QuerySingleOrDefault<HouseholdSummary>(@"
                SELECT h.Id, h.Building, h.Floor, h.Unit
                FROM member m
                INNER JOIN Households h ON h.Id = m.HouseholdId
                WHERE m.id = @UserId",
                new { UserId = userId });
        }

        public bool IsHouseholdHead(int userId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<bool?>(
                "SELECT IsHouseholdHead FROM member WHERE id = @UserId",
                new { UserId = userId }) ?? false;
        }

        public List<HouseholdSummary> GetActiveHouseholds()
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Query<HouseholdSummary>($@"
                SELECT h.Id, h.Building, h.Floor, h.Unit FROM Households h
                WHERE h.IsActive = 1
                {NaturalOrder}").ToList();
        }

        public List<HouseholdMember> GetMembers(int householdId)
        {
            using var connection = _dbManager.CreateConnection();
            return GetMembers(connection, householdId);
        }

        // 尚未綁定戶別的啟用中帳號，給「加入成員」的候選清單。最多 50 筆，可用關鍵字縮小。
        public List<UnassignedAccount> GetUnassignedAccounts(string? keyword)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Query<UnassignedAccount>(@"
                SELECT TOP 50 id AS UserId, userName AS UserName, ISNULL(email, N'') AS Email
                FROM member
                WHERE HouseholdId IS NULL AND isActive = 1
                  AND (@Keyword IS NULL OR userName LIKE @Keyword ESCAPE '\')
                ORDER BY userName",
                new { Keyword = string.IsNullOrWhiteSpace(keyword) ? null : "%" + EscapeLike(keyword.Trim()) + "%" }).ToList();
        }

        private static List<HouseholdMember> GetMembers(IDbConnection connection, int householdId)
        {
            // 戶長排第一，其他依帳號名稱。
            return connection.Query<HouseholdMember>(@"
                SELECT id AS UserId, userName AS UserName, ISNULL(email, N'') AS Email, ISNULL(phone, N'') AS Phone,
                       IsHouseholdHead, isActive AS IsActive
                FROM member
                WHERE HouseholdId = @HouseholdId
                ORDER BY IsHouseholdHead DESC, userName",
                new { HouseholdId = householdId }).ToList();
        }

        // 2601 / 2627：違反唯一索引或唯一條件約束。
        private static bool IsDuplicateKey(SqlException ex) => ex.Number == 2601 || ex.Number == 2627;

        // LIKE 的萬用字元（% _ [）與跳脫字元本身都加上反斜線，讓使用者輸入照字面比對。
        private static string EscapeLike(string value)
        {
            return value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[");
        }
    }

    // 帳號與它目前的戶別（加入、移出成員時判斷用）。
    public sealed class AccountHouseholdRow
    {
        public int UserId { get; set; }
        public string UserName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public int? HouseholdId { get; set; }
    }

    // 門牌重複：由資料庫唯一索引偵測，HouseholdService 轉成中文訊息。
    public sealed class DuplicateHouseholdAddressException : Exception
    {
    }
}
