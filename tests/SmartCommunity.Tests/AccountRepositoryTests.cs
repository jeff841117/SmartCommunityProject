using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 帳號資料表（member）與重設密碼驗證碼（PasswordResetCodes）的讀寫測試。
    // 用途：Repository 改用 Dapper 時，確認每個方法的結果都和原本一樣，特別是：
    // - 可為 NULL 的欄位（email / phone / role）讀出來的預設值
    // - 改密碼、停用帳號時登入版本號（authVersion）有 +1，讓舊登入失效
    // - 帳號管理頁的每一種篩選與分頁
    // 每個測試用自己的隨機帳號前綴，只看、只刪自己建立的資料。
    [Collection("Database")]
    public class AccountRepositoryTests
    {
        private static AccountRepository CreateRepository() =>
            new(new DBmanager(TestDatabase.ConnectionString));

        // userName 欄位是 VARCHAR(20)：前綴 9 碼 + 後綴 1 碼，遠低於上限。
        private static string NewPrefix() => "dpr" + Random.Shared.Next(100000, 999999);

        private static void CleanUp(string prefix)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                DELETE FROM PasswordResetCodes WHERE UserId IN (SELECT id FROM member WHERE userName LIKE @Prefix);
                DELETE FROM member WHERE userName LIKE @Prefix;", connection);
            command.Parameters.AddWithValue("@Prefix", prefix + "%");
            command.ExecuteNonQuery();
        }

        private static object? ScalarById(string sql, int id)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Id", id);
            return command.ExecuteScalar();
        }

        private static int AuthVersion(int id) => Convert.ToInt32(ScalarById("SELECT authVersion FROM member WHERE id = @Id", id));

        private static account NewAccount(string userName, string role = "user", bool isActive = true, string email = "", string phone = "") => new()
        {
            userName = userName,
            password = "hashed-password-placeholder",
            age = 28.5,
            email = email,
            phone = phone,
            role = role,
            isActive = isActive
        };

        [Fact]
        public void 新增與查詢帳號_空白欄位存成NULL並讀回預設值()
        {
            var prefix = NewPrefix();
            CleanUp(prefix);
            var repository = CreateRepository();

            try
            {
                // email / phone 空白要存成 NULL；role 空白存成 user。
                repository.CreateAccount(NewAccount(prefix + "a", role: " "));
                var created = repository.GetAccountByUserName(prefix + "a");

                Assert.NotNull(created);
                Assert.True(created!.id > 0);
                Assert.Equal(prefix + "a", created.userName);
                Assert.Equal("hashed-password-placeholder", created.password);
                Assert.Equal(28.5, created.age);
                Assert.Equal(string.Empty, created.email);
                Assert.Equal(string.Empty, created.phone);
                Assert.Equal("user", created.role);
                Assert.True(created.isActive);
                Assert.Equal(DBNull.Value, ScalarById("SELECT email FROM member WHERE id = @Id", created.id));
                Assert.Equal(DBNull.Value, ScalarById("SELECT phone FROM member WHERE id = @Id", created.id));

                // 舊資料 role 是 NULL 時，讀出來要當成 user。
                ScalarById("UPDATE member SET role = NULL WHERE id = @Id", created.id);
                Assert.Equal("user", repository.GetAccountByUserName(prefix + "a")!.role);
                Assert.Equal("user", repository.GetAuthState(created.id)!.Role);

                // 有填 email / phone 的帳號，用 email 查得到，欄位完整。
                repository.CreateAccount(NewAccount(prefix + "b", role: "manager", isActive: false,
                    email: prefix + "b@example.invalid", phone: "0911222333"));
                var byEmail = repository.GetAccountByEmail(prefix + "b@example.invalid");
                Assert.NotNull(byEmail);
                Assert.Equal(prefix + "b", byEmail!.userName);
                Assert.Equal("0911222333", byEmail.phone);
                Assert.Equal("manager", byEmail.role);
                Assert.False(byEmail.isActive);

                // 用編號查：欄位與用帳號查到的一致；不存在回 null。
                var byId = repository.GetAccountById(byEmail.id);
                Assert.NotNull(byId);
                Assert.Equal(prefix + "b", byId!.userName);
                Assert.Equal(byEmail.email, byId.email);
                Assert.Equal("manager", byId.role);
                Assert.False(byId.isActive);
                Assert.Null(repository.GetAccountById(-1));

                Assert.Null(repository.GetAccountByUserName(prefix + "z"));
                Assert.Null(repository.GetAccountByEmail(prefix + "z@example.invalid"));
            }
            finally
            {
                CleanUp(prefix);
            }
        }

        [Fact]
        public void 修改帳號與密碼_只有改到密碼時登入版本號才加一()
        {
            var prefix = NewPrefix();
            CleanUp(prefix);
            var repository = CreateRepository();

            try
            {
                repository.CreateAccount(NewAccount(prefix + "a", email: "old@example.invalid", phone: "0900000000"));
                var user = repository.GetAccountByUserName(prefix + "a")!;
                var version = AuthVersion(user.id);

                // 不改密碼：年齡、email、電話更新；密碼與版本號不變；空白 email 存成 NULL。
                repository.UpdateAccount(new account { id = user.id, age = 40, email = " ", phone = "0922333444", password = "" });
                var updated = repository.GetAccountByUserName(prefix + "a")!;
                Assert.Equal(40, updated.age);
                Assert.Equal(string.Empty, updated.email);
                Assert.Equal("0922333444", updated.phone);
                Assert.Equal("hashed-password-placeholder", updated.password);
                Assert.Equal(version, AuthVersion(user.id));

                // 一起改密碼：版本號 +1。
                repository.UpdateAccount(new account { id = user.id, age = 41, email = "new@example.invalid", phone = "", password = "new-hash" });
                updated = repository.GetAccountByUserName(prefix + "a")!;
                Assert.Equal("new-hash", updated.password);
                Assert.Equal("new@example.invalid", updated.email);
                Assert.Equal(version + 1, AuthVersion(user.id));

                // 重設密碼：版本號再 +1。
                repository.UpdatePasswordByUserId(user.id, "reset-hash");
                Assert.Equal("reset-hash", repository.GetAccountByUserName(prefix + "a")!.password);
                Assert.Equal(version + 2, AuthVersion(user.id));

                // 帳號不存在要丟業務規則例外（給使用者看得懂的訊息）。
                Assert.Throws<BusinessRuleException>(() => repository.UpdateAccount(new account { id = -1, age = 1 }));
                Assert.Throws<BusinessRuleException>(() => repository.UpdatePasswordByUserId(-1, "x"));
            }
            finally
            {
                CleanUp(prefix);
            }
        }

        [Fact]
        public void 登入狀態_版本號遞增與停用帳號都會反映()
        {
            var prefix = NewPrefix();
            CleanUp(prefix);
            var repository = CreateRepository();

            try
            {
                repository.CreateAccount(NewAccount(prefix + "a", role: "admin"));
                var id = repository.GetAccountByUserName(prefix + "a")!.id;

                var state = repository.GetAuthState(id)!;
                Assert.True(state.IsActive);
                Assert.Equal("admin", state.Role);

                repository.IncrementAuthVersion(id);
                Assert.Equal(state.AuthVersion + 1, repository.GetAuthState(id)!.AuthVersion);

                repository.ToggleAccountStatus(id, false);
                var disabled = repository.GetAuthState(id)!;
                Assert.False(disabled.IsActive);
                Assert.Equal(state.AuthVersion + 2, disabled.AuthVersion);
                Assert.False(repository.GetAccountByUserName(prefix + "a")!.isActive);

                repository.ToggleAccountStatus(id, true);
                Assert.True(repository.GetAuthState(id)!.IsActive);

                Assert.Null(repository.GetAuthState(-1));
                Assert.Throws<BusinessRuleException>(() => repository.ToggleAccountStatus(-1, true));
            }
            finally
            {
                CleanUp(prefix);
            }
        }

        [Fact]
        public void 帳號管理篩選與分頁_結果正確()
        {
            var prefix = NewPrefix();
            CleanUp(prefix);
            var repository = CreateRepository();

            try
            {
                repository.CreateAccount(NewAccount(prefix + "a", role: "user", email: prefix + "a@example.invalid", phone: "0933000111"));
                repository.CreateAccount(NewAccount(prefix + "b", role: "manager", isActive: false));
                repository.CreateAccount(NewAccount(prefix + "c", role: "admin"));

                List<string> Names(AccountManagementFilter filter) =>
                    repository.GetAccounts(filter).Items.Select(a => a.userName).ToList();

                AccountManagementFilter Filter() => new() { Keyword = prefix, PageSize = 100 };

                // 帳號模糊搜尋，依 id 排序
                var all = repository.GetAccounts(Filter());
                Assert.Equal(3, all.TotalCount);
                Assert.Equal(new List<string> { prefix + "a", prefix + "b", prefix + "c" }, all.Items.Select(a => a.userName).ToList());

                // 完全比對
                var exact = Filter();
                exact.Keyword = " " + prefix + "b ";
                exact.ExactMatch = true;
                Assert.Equal(new List<string> { prefix + "b" }, Names(exact));

                var exactPrefixOnly = Filter();
                exactPrefixOnly.ExactMatch = true;
                Assert.Empty(Names(exactPrefixOnly));

                // 依 email / 電話搜尋；不認得的搜尋欄位一律當成帳號
                Assert.Equal(new List<string> { prefix + "a" }, Names(new AccountManagementFilter { SearchField = "email", Keyword = prefix + "a@" }));
                Assert.Equal(new List<string> { prefix + "a" }, Names(new AccountManagementFilter { SearchField = "phone", Keyword = "0933000111", ExactMatch = true }));
                var unknownField = Filter();
                unknownField.SearchField = "password";
                Assert.Equal(3, repository.GetAccounts(unknownField).TotalCount);

                // 角色：單一角色、管理群組（manager + admin）
                var userRole = Filter();
                userRole.Role = "user";
                Assert.Equal(new List<string> { prefix + "a" }, Names(userRole));

                var managerGroup = Filter();
                managerGroup.Role = "manager-group";
                Assert.Equal(new List<string> { prefix + "b", prefix + "c" }, Names(managerGroup));

                // 狀態
                var inactive = Filter();
                inactive.Status = "inactive";
                Assert.Equal(new List<string> { prefix + "b" }, Names(inactive));

                var active = Filter();
                active.Status = "active";
                Assert.Equal(new List<string> { prefix + "a", prefix + "c" }, Names(active));

                // 分頁：每頁 2 筆，第 2 頁剩 1 筆
                var page2 = Filter();
                page2.PageSize = 2;
                page2.Page = 2;
                var page2Result = repository.GetAccounts(page2);
                Assert.Equal(3, page2Result.TotalCount);
                Assert.Equal(new List<string> { prefix + "c" }, page2Result.Items.Select(a => a.userName).ToList());

                // 不合理的分頁參數會被修正：頁碼至少 1、每頁預設 10、最多 100
                var badPaging = Filter();
                badPaging.Page = -3;
                badPaging.PageSize = 0;
                var badPagingResult = repository.GetAccounts(badPaging);
                Assert.Equal(1, badPagingResult.Page);
                Assert.Equal(10, badPagingResult.PageSize);

                var tooLarge = Filter();
                tooLarge.PageSize = 1000;
                Assert.Equal(100, repository.GetAccounts(tooLarge).PageSize);

                // GetAllAccounts 實際就是「第 1 頁、每頁 100 筆、依 id 排序」，最多 100 筆。
                // 不用它找剛建立的帳號：測試庫累積超過 100 個帳號時會找不到（找特定帳號請用 GetAccountById）。
                var firstPage = repository.GetAccounts(new AccountManagementFilter { Page = 1, PageSize = 100 }).Items;
                var everyone = repository.GetAllAccounts();
                Assert.True(everyone.Count <= 100);
                Assert.Equal(firstPage.Select(a => a.id), everyone.Select(a => a.id));
            }
            finally
            {
                CleanUp(prefix);
            }
        }

        // 帳號名稱、email 不可重複：重複時不新增，並回傳是哪一項重複；email 比對不分大小寫、前後空白不算；
        // 沒填 email 的帳號可以有很多個。資料庫也要有對應的唯一索引當最後防線。
        [Fact]
        public void 新增帳號_帳號名稱或email重複時不建立並回傳原因()
        {
            var prefix = NewPrefix();
            CleanUp(prefix);
            var repository = CreateRepository();

            int Count() => Convert.ToInt32(TestDatabase.Scalar(
                $"SELECT COUNT(*) FROM member WHERE userName LIKE '{prefix}%' AND @EquipmentId = 0", 0));

            try
            {
                var email = prefix + "@example.invalid";
                Assert.Equal(CreateAccountResult.Created, repository.CreateAccount(NewAccount(prefix + "a", email: email)));

                // 同帳號名稱（換一個 email）：不建立。
                Assert.Equal(CreateAccountResult.DuplicateUserName,
                    repository.CreateAccount(NewAccount(prefix + "a", email: prefix + "other@example.invalid")));

                // 同 email（大小寫不同、前後有空白）：不建立。
                Assert.Equal(CreateAccountResult.DuplicateEmail,
                    repository.CreateAccount(NewAccount(prefix + "b", email: "  " + email.ToUpperInvariant() + " ")));
                Assert.Equal(1, Count());

                // 沒填 email 的帳號可以有多個。
                Assert.Equal(CreateAccountResult.Created, repository.CreateAccount(NewAccount(prefix + "c")));
                Assert.Equal(CreateAccountResult.Created, repository.CreateAccount(NewAccount(prefix + "d", email: " ")));
                Assert.Equal(3, Count());

                // 資料庫唯一索引存在：繞過程式直接寫入重複資料也會被擋。
                var ex = Assert.Throws<SqlException>(() => TestDatabase.Scalar(
                    $"INSERT INTO member(userName, password, age, role, isActive) VALUES('{prefix}a', 'x', 1, 'user', 1); SELECT @EquipmentId", 0));
                Assert.Contains("UX_member_userName", ex.Message);
                ex = Assert.Throws<SqlException>(() => TestDatabase.Scalar(
                    $"INSERT INTO member(userName, password, age, email, role, isActive) VALUES('{prefix}e', 'x', 1, '{email}', 'user', 1); SELECT @EquipmentId", 0));
                Assert.Contains("UX_member_email", ex.Message);
                Assert.Equal(3, Count());

                // 修改帳號時把 email 改成別人的（含前後空白）也會被擋：
                // 資料庫回「違反唯一索引」，AccountService.UpdateAccount 會把它轉成「帳號名稱或電子郵箱已被使用」。
                var other = repository.GetAccountByUserName(prefix + "c")!;
                var updateEx = Assert.Throws<SqlException>(() =>
                    repository.UpdateAccount(new account { id = other.id, age = 30, email = " " + email + " ", phone = "", password = "" }));
                Assert.True(updateEx.Number is 2601 or 2627, $"預期唯一索引錯誤，實際是 {updateEx.Number}");
                Assert.Equal(string.Empty, repository.GetAccountByUserName(prefix + "c")!.email);
            }
            finally
            {
                CleanUp(prefix);
            }
        }

        [Fact]
        public void 重設密碼驗證碼_新增查詢與各種狀態更新()
        {
            var prefix = NewPrefix();
            CleanUp(prefix);
            var repository = CreateRepository();

            try
            {
                var email = prefix + "@example.invalid";
                repository.CreateAccount(NewAccount(prefix + "a", email: email));
                var userId = repository.GetAccountByUserName(prefix + "a")!.id;
                var expiredAt = new DateTime(2030, 1, 2, 3, 4, 5);

                PasswordResetCodeRecord NewCode(string code) => new()
                {
                    UserId = userId,
                    Email = email,
                    Code = code,
                    ExpiredAt = expiredAt,
                    UsedAt = null,
                    Status = 1
                };

                // 同一組驗證碼申請兩次，查到的是最新那一筆。
                repository.CreatePasswordResetCode(NewCode("111111"));
                repository.CreatePasswordResetCode(NewCode("111111"));
                var latest = repository.GetLatestPasswordResetCode(email, "111111");
                Assert.NotNull(latest);
                Assert.Equal(userId, latest!.UserId);
                Assert.Equal(email, latest.Email);
                Assert.Equal("111111", latest.Code);
                Assert.Equal(expiredAt, latest.ExpiredAt);
                Assert.Null(latest.UsedAt);
                Assert.Equal(1, latest.Status);
                Assert.Equal(latest.Id, Convert.ToInt32(ScalarById(
                    "SELECT MAX(Id) FROM PasswordResetCodes WHERE UserId = @Id", userId)));

                Assert.Null(repository.GetLatestPasswordResetCode(email, "999999"));

                // 驗證成功：狀態 2，寫入使用時間
                repository.MarkPasswordResetCodeAsVerified(latest.Id);
                var verified = repository.GetLatestPasswordResetCode(email, "111111")!;
                Assert.Equal(2, verified.Status);
                Assert.NotNull(verified.UsedAt);

                // 過期：狀態 3
                repository.CreatePasswordResetCode(NewCode("222222"));
                var second = repository.GetLatestPasswordResetCode(email, "222222")!;
                repository.MarkPasswordResetCodeAsExpired(second.Id);
                Assert.Equal(3, repository.GetLatestPasswordResetCode(email, "222222")!.Status);

                // 只作廢指定的一組：另一組有效的不受影響
                repository.CreatePasswordResetCode(NewCode("333333"));
                repository.CreatePasswordResetCode(NewCode("444444"));
                repository.CancelPasswordResetCode(userId, "333333");
                Assert.Equal(4, repository.GetLatestPasswordResetCode(email, "333333")!.Status);
                Assert.Equal(1, repository.GetLatestPasswordResetCode(email, "444444")!.Status);

                // 作廢全部有效的：只動狀態 1 的，已驗證 / 已過期的維持原狀
                repository.CancelActivePasswordResetCodes(userId, email);
                Assert.Equal(4, repository.GetLatestPasswordResetCode(email, "444444")!.Status);
                Assert.Equal(2, repository.GetLatestPasswordResetCode(email, "111111")!.Status);
                Assert.Equal(3, repository.GetLatestPasswordResetCode(email, "222222")!.Status);
            }
            finally
            {
                CleanUp(prefix);
            }
        }
    }
}
