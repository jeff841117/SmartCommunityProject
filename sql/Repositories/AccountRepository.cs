using Dapper;
using sql.Models;

namespace sql.Repositories
{
    // AccountRepository 專門處理 member 資料表（帳號）與 PasswordResetCodes（重設密碼驗證碼）的讀寫。
    //
    // 已改用 Dapper：
    // - 查詢結果依「欄位名稱 = 屬性名稱」（不分大小寫）自動轉成 account / PasswordResetCodeRecord。
    // - 可為 NULL 的欄位（email、phone、role）在 SQL 裡就用 ISNULL 換成預設值（見 AccountColumns），
    //   讓「NULL 讀出來變成什麼」寫在 SQL 一眼看得到，不依賴模型屬性的初始值。
    // - 參數直接傳匿名物件，Dapper 一律參數化；C# 的 null 會轉成資料庫的 NULL。
    // - Dapper 遇到未開啟的連線會自己開關，所以單一查詢不用手動 Open。
    // 之後若帳號多了新欄位：在 account 模型加屬性，並把欄位補進 AccountColumns 與 INSERT / UPDATE。
    public class AccountRepository
    {
        // 帳號查詢共用的欄位清單（GetAccounts、GetAccountByUserName、GetAccountByEmail）。
        // NULL 的預設值和舊版手寫映射相同：email / phone → 空字串、role → user。
        private const string AccountColumns = @"
                    id,
                    userName,
                    password,
                    age,
                    ISNULL(email, N'') AS email,
                    ISNULL(phone, N'') AS phone,
                    ISNULL(role, N'user') AS role,
                    isActive";

        private readonly DBmanager _dbManager;

        public AccountRepository(DBmanager dbManager)
        {
            _dbManager = dbManager;
        }

        // 注意：實際最多只回 100 筆（GetAccounts 會把每頁筆數限制在 100），不是真的「全部」。
        // 要找特定帳號請用 GetAccountById / GetAccountByUserName。
        public List<account> GetAllAccounts()
        {
            return GetAccounts(new AccountManagementFilter
            {
                Page = 1,
                PageSize = 500
            }).Items;
        }

        public AccountManagementQueryResult GetAccounts(AccountManagementFilter filter)
        {
            var normalizedFilter = NormalizeFilter(filter);
            var whereParts = BuildWhereParts(normalizedFilter);
            var whereClause = whereParts.Count == 0
                ? string.Empty
                : " WHERE " + string.Join(" AND ", whereParts);
            var parameters = BuildFilterParameters(normalizedFilter);

            using var connection = _dbManager.CreateConnection();
            connection.Open(); // 總數與資料兩個查詢共用同一條連線

            var totalCount = connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM member{whereClause}", parameters);

            // 注意：這裡的 PageSize 是「修正後」的值（NormalizeFilter 會把 500 限制成 100），
            // 所以 GetAllAccounts 實際一次最多拿 100 筆，和改寫前的行為一致。
            parameters.Add("offset", (normalizedFilter.Page - 1) * normalizedFilter.PageSize);
            parameters.Add("pageSize", normalizedFilter.PageSize);

            var items = connection.Query<account>($@"
                SELECT {AccountColumns}
                FROM member
                {whereClause}
                ORDER BY id
                OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY", parameters).ToList();

            return new AccountManagementQueryResult
            {
                Items = items,
                TotalCount = totalCount,
                Page = normalizedFilter.Page,
                PageSize = normalizedFilter.PageSize
            };
        }

        // 用帳號編號查單一帳號；找不到回 null。
        // 後台要對某個帳號做操作（例如停用）時用這個，不要從 GetAllAccounts 的清單裡找：那份清單有筆數上限。
        public account? GetAccountById(int id)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QueryFirstOrDefault<account>($@"
                SELECT {AccountColumns}
                FROM member
                WHERE id = @id", new { id });
        }

        public account? GetAccountByUserName(string username)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QueryFirstOrDefault<account>($@"
                SELECT TOP 1 {AccountColumns}
                FROM member
                WHERE userName = @userName", new { userName = username });
        }

        public account? GetAccountByEmail(string email)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QueryFirstOrDefault<account>($@"
                SELECT TOP 1 {AccountColumns}
                FROM member
                WHERE email = @email", new { email });
        }

        public PasswordResetCodeRecord? GetLatestPasswordResetCode(string email, string code)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QueryFirstOrDefault<PasswordResetCodeRecord>(@"
                SELECT TOP 1 Id, UserId, Email, Code, ExpiredAt, UsedAt, Status
                FROM PasswordResetCodes
                WHERE Email = @email AND Code = @code
                ORDER BY Id DESC", new { email, code });
        }

        public void CancelActivePasswordResetCodes(int userId, string email)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                UPDATE PasswordResetCodes
                SET Status = 4
                WHERE UserId = @userId
                  AND Email = @email
                  AND Status = 1", new { userId, email });
        }

        // 只作廢「某一組」驗證碼（背景寄信失敗時使用）。
        // 不用 CancelActivePasswordResetCodes 的原因：使用者可能在寄信期間又申請了新的一組，
        // 那組新的不應該因為舊信寄失敗而被一起作廢。
        public void CancelPasswordResetCode(int userId, string code)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                UPDATE PasswordResetCodes
                SET Status = 4
                WHERE UserId = @userId
                  AND Code = @code
                  AND Status = 1", new { userId, code });
        }

        public void CreatePasswordResetCode(PasswordResetCodeRecord resetCode)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                INSERT INTO PasswordResetCodes(UserId, Email, Code, ExpiredAt, UsedAt, Status)
                VALUES(@UserId, @Email, @Code, @ExpiredAt, @UsedAt, @Status)", resetCode);
        }

        public void MarkPasswordResetCodeAsExpired(int id)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute("UPDATE PasswordResetCodes SET Status = 3 WHERE Id = @id", new { id });
        }

        public void MarkPasswordResetCodeAsVerified(int id)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                UPDATE PasswordResetCodes
                SET Status = 2,
                    UsedAt = GETDATE()
                WHERE Id = @id", new { id });
        }

        public void UpdatePasswordByUserId(int userId, string newPassword)
        {
            using var connection = _dbManager.CreateConnection();
            var affectedRows = connection.Execute(@"
                UPDATE member
                SET password = @password,
                    authVersion = authVersion + 1   -- 改密碼後，其他裝置上的舊登入一律失效
                WHERE id = @id", new { id = userId, password = newPassword });

            if (affectedRows == 0)
            {
                throw new BusinessRuleException("找不到要更新密碼的帳號。");
            }
        }

        public void CreateAccount(account user)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                INSERT INTO member(userName, password, age, email, phone, role, isActive)
                VALUES(@userName, @password, @age, @email, @phone, @role, @isActive)",
                new
                {
                    user.userName,
                    user.password,
                    user.age,
                    // 空白的 email / phone 存成 NULL；空白角色存成 user。
                    email = NullIfBlank(user.email),
                    phone = NullIfBlank(user.phone),
                    role = string.IsNullOrWhiteSpace(user.role) ? "user" : user.role,
                    user.isActive
                });
        }

        public void UpdateAccount(account user)
        {
            using var connection = _dbManager.CreateConnection();

            // 沒填新密碼就不動密碼與登入版本號；有填才一起更新。
            var updatePassword = !string.IsNullOrWhiteSpace(user.password);
            var sql = updatePassword
                ? @"
                    UPDATE member
                    SET password = @password,
                        authVersion = authVersion + 1,   -- 改密碼後，舊登入一律失效
                        age = @age,
                        email = @email,
                        phone = @phone
                    WHERE id = @id"
                : @"
                    UPDATE member
                    SET age = @age,
                        email = @email,
                        phone = @phone
                    WHERE id = @id";

            var affectedRows = connection.Execute(sql, new
            {
                user.id,
                user.age,
                email = NullIfBlank(user.email),
                phone = NullIfBlank(user.phone),
                user.password // 不改密碼的 SQL 沒有 @password，Dapper 不會送出這個參數
            });

            if (affectedRows == 0)
            {
                throw new BusinessRuleException("找不到要更新的帳號。");
            }
        }

        // 取得驗證登入 Cookie 需要的帳號狀態（是否啟用、角色、登入版本號）；帳號不存在回 null。
        // 欄位別名要和 MemberAuthState 建構子的參數名稱、型別一致，Dapper 才能直接用建構子建立。
        public MemberAuthState? GetAuthState(int id)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QueryFirstOrDefault<MemberAuthState>(@"
                SELECT
                    ISNULL(isActive, 1) AS IsActive,   -- 和舊寫法一致：NULL 視為啟用
                    ISNULL(role, N'user') AS Role,
                    authVersion AS AuthVersion
                FROM member
                WHERE id = @id", new { id });
        }

        // 登入版本號 +1：讓這個帳號所有已發出的登入 Cookie 失效（登出時使用）。
        public void IncrementAuthVersion(int id)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                UPDATE member
                SET authVersion = authVersion + 1
                WHERE id = @id", new { id });
        }

        public void ToggleAccountStatus(int id, bool isActive)
        {
            using var connection = _dbManager.CreateConnection();
            var affectedRows = connection.Execute(@"
                UPDATE member
                SET isActive = @isActive,
                    authVersion = authVersion + 1   -- 停用時讓對方已登入的 Cookie 立刻失效
                WHERE id = @id", new { id, isActive });

            if (affectedRows == 0)
            {
                throw new BusinessRuleException("找不到要更新狀態的帳號。");
            }
        }

        private static string? NullIfBlank(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value;

        private static AccountManagementFilter NormalizeFilter(AccountManagementFilter filter)
        {
            return new AccountManagementFilter
            {
                SearchField = NormalizeSearchField(filter.SearchField),
                Keyword = string.IsNullOrWhiteSpace(filter.Keyword) ? null : filter.Keyword.Trim(),
                ExactMatch = filter.ExactMatch,
                Role = string.IsNullOrWhiteSpace(filter.Role) ? null : filter.Role.Trim(),
                Status = string.IsNullOrWhiteSpace(filter.Status) ? null : filter.Status.Trim(),
                Page = filter.Page <= 0 ? 1 : filter.Page,
                PageSize = filter.PageSize <= 0 ? 10 : Math.Min(filter.PageSize, 100)
            };
        }

        private static string NormalizeSearchField(string? searchField)
        {
            return searchField switch
            {
                "email" => "email",
                "phone" => "phone",
                _ => "userName"
            };
        }

        // 篩選條件：欄位名稱只會是固定白名單（userName / email / phone），使用者輸入一律走參數。
        // 新增篩選條件時，這裡和 BuildFilterParameters 要一起改。
        private static List<string> BuildWhereParts(AccountManagementFilter filter)
        {
            var whereParts = new List<string>();

            if (!string.IsNullOrWhiteSpace(filter.Keyword))
            {
                var columnName = filter.SearchField switch
                {
                    "email" => "email",
                    "phone" => "phone",
                    _ => "userName"
                };

                whereParts.Add(filter.ExactMatch
                    ? $"{columnName} = @keyword"
                    : $"{columnName} LIKE @keyword");
            }

            if (!string.IsNullOrWhiteSpace(filter.Role))
            {
                if (filter.Role == "manager-group")
                {
                    whereParts.Add("(role = 'manager' OR role = 'admin')");
                }
                else
                {
                    whereParts.Add("role = @role");
                }
            }

            if (!string.IsNullOrWhiteSpace(filter.Status))
            {
                whereParts.Add("isActive = @isActive");
            }

            return whereParts;
        }

        private static DynamicParameters BuildFilterParameters(AccountManagementFilter filter)
        {
            var parameters = new DynamicParameters();

            if (!string.IsNullOrWhiteSpace(filter.Keyword))
            {
                parameters.Add("keyword", filter.ExactMatch ? filter.Keyword! : $"%{filter.Keyword}%");
            }

            if (!string.IsNullOrWhiteSpace(filter.Role) && filter.Role != "manager-group")
            {
                parameters.Add("role", filter.Role!);
            }

            if (!string.IsNullOrWhiteSpace(filter.Status))
            {
                parameters.Add("isActive", filter.Status == "active");
            }

            return parameters;
        }
    }

    // 驗證登入 Cookie 用的帳號狀態快照。
    public sealed record MemberAuthState(bool IsActive, string Role, int AuthVersion);
}
