using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SmartCommunity.Tests
{
    // 登入與權限的端到端測試：在測試裡實際啟動整個網站（連到測試資料庫），用 HTTP 請求驗證。
    //
    // 驗證的規則：
    // - 沒登入呼叫管理者 API → 401；一般會員 → 403；管理者 → 200。回應都是統一格式的 JSON。
    // - 認證 Cookie 設了 HttpOnly 與 SameSite，每次登入都簽發新的一張（避免 Session 固定攻擊）。
    // - 登出後 Cookie 失效。
    // - 一般頁面沒登入會被導向登入頁，而不是回 JSON。
    [Collection("Database")]
    public class AuthenticationTests : IClassFixture<AuthenticationTests.SiteFactory>
    {
        private const string Password = "AuthTest!1";
        private readonly SiteFactory _factory;

        public AuthenticationTests(SiteFactory factory)
        {
            _factory = factory;
            CreateAccount("auth_test_user", "user");
            CreateAccount("auth_test_manager", "manager");
        }

        [Fact]
        public async Task 管理者API_未登入401_一般會員403_管理者200()
        {
            var anonymous = NewClient();
            var anonymousResponse = await anonymous.GetAsync("/api/admin/action-logs");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
            Assert.False((await ReadJson(anonymousResponse)).GetProperty("success").GetBoolean());

            var member = NewClient();
            await Login(member, "auth_test_user");
            var memberResponse = await member.GetAsync("/api/admin/action-logs");
            Assert.Equal(HttpStatusCode.Forbidden, memberResponse.StatusCode);
            Assert.Equal("您沒有管理員權限。", (await ReadJson(memberResponse)).GetProperty("message").GetString());

            var manager = NewClient();
            await Login(manager, "auth_test_manager");
            var managerResponse = await manager.GetAsync("/api/admin/action-logs");
            Assert.Equal(HttpStatusCode.OK, managerResponse.StatusCode);
        }

        [Fact]
        public async Task 認證Cookie_有HttpOnly與SameSite_每次登入都是新的一張()
        {
            var first = await Login(NewClient(), "auth_test_user");
            var second = await Login(NewClient(), "auth_test_user");

            Assert.Contains("httponly", first, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", first, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(CookieValue(first), CookieValue(second));
        }

        // 伺服器端撤銷：登出後，就算有人事先複製了 Cookie，拿舊 Cookie 重送也要失效。
        [Fact]
        public async Task 登出後_重送舊Cookie也失效()
        {
            var client = NewClient();
            var cookie = CookieValue(await Login(client, "auth_test_user"));
            Assert.True(await IsLoggedIn(await SendWithCookie(cookie, "/api/account/current-user")));

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/account/logout", null)).StatusCode);

            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/reservations/me")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendWithCookie(cookie, "/api/reservations/me")).StatusCode);
        }

        [Fact]
        public async Task 管理者停用帳號後_對方的登入立刻失效()
        {
            var memberCookie = CookieValue(await Login(NewClient(), "auth_test_user"));
            Assert.Equal(HttpStatusCode.OK, (await SendWithCookie(memberCookie, "/api/reservations/me")).StatusCode);

            var manager = NewClient();
            await Login(manager, "auth_test_manager");
            var toggle = await PostWithPageToken(manager, "/Home/Index", "/Home/ToggleAccountStatus", new Dictionary<string, string>
            {
                ["id"] = GetUserId("auth_test_user").ToString(),
                ["isActive"] = "false"
            });
            Assert.True((await ReadJson(toggle)).GetProperty("success").GetBoolean());

            Assert.Equal(HttpStatusCode.Unauthorized, (await SendWithCookie(memberCookie, "/api/reservations/me")).StatusCode);
        }

        // 舊寫法從「全部帳號清單」找停用目標，但清單最多只有 100 筆，帳號超過 100 個後，
        // 排在後面的帳號會被回「找不到要更新的帳號」。這裡先塞 101 個帳號，讓目標排在第 102 個以後。
        [Fact]
        public async Task 帳號超過100個時_仍能停用排在後面的帳號()
        {
            const string fillerPrefix = "fill_auth_";
            using (var connection = new SqlConnection(TestDatabase.ConnectionString))
            {
                connection.Open();
                using var command = new SqlCommand(@"
                    DELETE FROM member WHERE userName LIKE 'fill[_]auth[_]%' OR userName = 'auth_test_far';
                    INSERT INTO member(userName, password, age, email, phone, role, isActive)
                    SELECT TOP 101 CONCAT(@Prefix, ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), 'x', 30, NULL, NULL, 'user', 1
                    FROM sys.all_objects;", connection);
                command.Parameters.AddWithValue("@Prefix", fillerPrefix);
                command.ExecuteNonQuery();
            }

            try
            {
                CreateAccount("auth_test_far", "user"); // 最後建立，id 最大
                var targetId = GetUserId("auth_test_far");

                var manager = NewClient();
                await Login(manager, "auth_test_manager");
                var toggle = await PostWithPageToken(manager, "/Home/Index", "/Home/ToggleAccountStatus", new Dictionary<string, string>
                {
                    ["id"] = targetId.ToString(),
                    ["isActive"] = "false"
                });

                var json = await ReadJson(toggle);
                Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
                Assert.False(IsActive(targetId));
            }
            finally
            {
                using var connection = new SqlConnection(TestDatabase.ConnectionString);
                connection.Open();
                using var command = new SqlCommand(
                    "DELETE FROM member WHERE userName LIKE 'fill[_]auth[_]%' OR userName = 'auth_test_far';", connection);
                command.ExecuteNonQuery();
            }
        }

        [Fact]
        public async Task 管理者不能停用自己的帳號()
        {
            var manager = NewClient();
            await Login(manager, "auth_test_manager");
            var managerId = GetUserId("auth_test_manager");

            var toggle = await PostWithPageToken(manager, "/Home/Index", "/Home/ToggleAccountStatus", new Dictionary<string, string>
            {
                ["id"] = managerId.ToString(),
                ["isActive"] = "false"
            });

            var json = await ReadJson(toggle);
            Assert.False(json.GetProperty("success").GetBoolean());
            Assert.Equal("不能停用目前登入中的帳號", json.GetProperty("message").GetString());
            Assert.True(IsActive(managerId));
        }

        // 直接在資料庫把管理者降級（例如 DBA 手動修改），快取過期後舊 Cookie 的管理權限要失效。
        // 這裡用新開的網站（快取是空的）模擬「快取已過期」。
        [Fact]
        public async Task 角色被降級後_舊Cookie不再有管理權限()
        {
            var cookie = CookieValue(await Login(NewClient(), "auth_test_manager"));
            using (var connection = new SqlConnection(TestDatabase.ConnectionString))
            {
                connection.Open();
                using var command = new SqlCommand("UPDATE member SET role = 'user' WHERE userName = 'auth_test_manager'", connection);
                command.ExecuteNonQuery();
            }

            using var freshSite = new SiteFactory();
            var client = freshSite.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/action-logs")).StatusCode);
        }

        // ===== CSRF 防護 =====

        [Fact]
        public async Task API的POST缺少X_Requested_With標頭_被拒絕()
        {
            var client = NewClient(withApiHeader: false);
            var response = await client.PostAsJsonAsync("/api/account/login", new { userName = "auth_test_user", password = Password });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(h => h.StartsWith(".SmartCommunity.Auth=")));
        }

        // 模擬其他網站偷偷送出的請求：帶著管理者的登入 Cookie，但沒有防偽 token。
        [Fact]
        public async Task 頁面的POST缺少防偽token_被拒絕且資料不變()
        {
            var manager = NewClient();
            await Login(manager, "auth_test_manager");
            var targetId = GetUserId("auth_test_user");

            var forged = await manager.PostAsync("/Home/ToggleAccountStatus", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = targetId.ToString(),
                ["isActive"] = "false"
            }));

            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            Assert.Equal("頁面已過期或驗證失敗，請重新整理頁面後再試一次。", (await ReadJson(forged)).GetProperty("message").GetString());
            Assert.True(IsActive(targetId));
        }

        [Fact]
        public async Task 登出只接受POST_其他網站不能用連結把人登出()
        {
            var client = NewClient();
            await Login(client, "auth_test_user");

            var getLogout = await client.GetAsync("/Account/Logout");
            Assert.NotEqual(HttpStatusCode.Redirect, getLogout.StatusCode);
            Assert.True(await IsLoggedIn(await client.GetAsync("/api/account/current-user")));
        }

        // 寫了 action="/..." 的表單，Tag Helper 預設不會自動加防偽欄位（曾因此讓登出、刪除設備全部失敗），
        // 所以逐頁檢查：每個 POST 表單都要帶 __RequestVerificationToken。
        [Fact]
        public async Task 所有頁面的POST表單都帶防偽token()
        {
            var anonymous = NewClient();
            var manager = NewClient();
            await Login(manager, "auth_test_manager");

            var pages = new List<(HttpClient Client, string Path)>
            {
                (anonymous, "/Account/Login"),
                (anonymous, "/Account/ForgotPassword"),
                (manager, "/Equipment/Index"),
                (manager, "/Equipment/addEquipment"),
                (manager, "/Equipment/Reservation"),
                (manager, "/Equipment/MyReservations"),
                (manager, "/Equipment/ReservationDashboard"),
                (manager, "/Home/Index"),
                (manager, "/Home/addAccount"),
                (manager, "/Home/AdminActionLogs"),
                (manager, "/Households/Index"),
                (manager, "/Households/Mine"),
                (manager, "/Announcements/Index"),
                (manager, "/Announcements/Manage"),
                (manager, "/Parcels/Mine"),
                (manager, "/Parcels/Manage"),
                (manager, "/Bills/Mine"),
                (manager, "/Bills/Manage")
            };

            var checkedForms = 0;
            foreach (var (client, path) in pages)
            {
                var response = await client.GetAsync(path);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} 回 {(int)response.StatusCode}");
                var html = await response.Content.ReadAsStringAsync();
                foreach (System.Text.RegularExpressions.Match form in System.Text.RegularExpressions.Regex.Matches(
                    html, "<form[^>]*method=\"post\"[^>]*>.*?</form>",
                    System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    checkedForms++;
                    Assert.True(form.Value.Contains("__RequestVerificationToken"), $"{path} 有 POST 表單沒有防偽欄位：{form.Value[..Math.Min(120, form.Value.Length)]}");
                }
            }

            Assert.True(checkedForms >= 10, $"只找到 {checkedForms} 個 POST 表單，頁面可能沒有正確載入");
        }

        // 登入頁的「註冊新帳號」要讓未登入的人能完成註冊；建立的帳號一律是一般使用者，表單仍要帶防偽 token。
        [Fact]
        public async Task 未登入可以從註冊頁建立一般帳號_沒帶防偽token會被擋()
        {
            var userName = "reg_" + Guid.NewGuid().ToString("N")[..8];
            var noTokenUser = userName + "x";
            try
            {
                var client = NewClient(withApiHeader: false);
                var page = await client.GetAsync("/Home/addAccount");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                var html = await page.Content.ReadAsStringAsync();
                Assert.Contains("返回登入", html);
                var token = System.Text.RegularExpressions.Regex.Match(
                    html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"");
                Assert.True(token.Success, "註冊頁找不到防偽欄位");

                Dictionary<string, string> Form(string name) => new()
                {
                    ["UserName"] = name,
                    ["Password"] = "RegTest!123",
                    ["Age"] = "25",
                    ["Email"] = name + "@example.invalid",
                    ["Phone"] = "0900000000"
                };

                // 沒帶 token：被 CSRF 防護擋下，不會建立帳號。
                // 一般表單驗證失敗時會導回來源頁並顯示「頁面已過期」，這裡沒有來源頁，所以導回首頁（見 CsrfProtection）。
                var rejected = await client.PostAsync("/Home/addAccount", new FormUrlEncodedContent(Form(noTokenUser)));
                Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
                Assert.Equal("/", rejected.Headers.Location!.ToString());
                Assert.Equal(0, TestDatabase.Scalar($"SELECT COUNT(*) FROM member WHERE userName = '{noTokenUser}' AND @EquipmentId = 0", 0));

                // 帶 token：建立成功並回到登入頁。
                var form = Form(userName);
                form["__RequestVerificationToken"] = System.Net.WebUtility.HtmlDecode(token.Groups[1].Value);
                var created = await client.PostAsync("/Home/addAccount", new FormUrlEncodedContent(form));
                // 成功後導回登入頁；登入頁是網站預設路由，所以網址是「/」。
                // 成功或失敗都導向「/」，真正的判斷依據是下面資料庫裡有沒有建立帳號。
                Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
                Assert.Equal("/", created.Headers.Location!.ToString());

                using var connection = new SqlConnection(TestDatabase.ConnectionString);
                connection.Open();
                using var command = new SqlCommand("SELECT role FROM member WHERE userName = @UserName", connection);
                command.Parameters.AddWithValue("@UserName", userName);
                Assert.Equal("user", command.ExecuteScalar());
            }
            finally
            {
                using var connection = new SqlConnection(TestDatabase.ConnectionString);
                connection.Open();
                using var command = new SqlCommand("DELETE FROM member WHERE userName IN (@A, @B)", connection);
                command.Parameters.AddWithValue("@A", userName);
                command.Parameters.AddWithValue("@B", noTokenUser);
                command.ExecuteNonQuery();
            }
        }

        // 註冊失敗時要告訴使用者原因：帳號重複、email 重複（不分大小寫）、帳號太長，都留在註冊頁並顯示對應訊息，不建立帳號。
        // 同一個來源 IP 每分鐘最多送出 10 次註冊，第 11 次回 429。
        [Fact]
        public async Task 註冊失敗會顯示原因_同一IP送太多次會被限流()
        {
            var baseName = "rgd_" + Guid.NewGuid().ToString("N")[..8];
            var email = baseName + "@example.invalid";
            try
            {
                var client = NewClient(withApiHeader: false);
                var html = await client.GetStringAsync("/Home/addAccount");
                var token = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(
                    html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value);
                Assert.False(string.IsNullOrEmpty(token), "註冊頁找不到防偽欄位");

                Task<HttpResponseMessage> Register(string name, string mail) => client.PostAsync("/Home/addAccount", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["UserName"] = name,
                    ["Password"] = "RegTest!123",
                    ["Age"] = "25",
                    ["Email"] = mail,
                    ["Phone"] = "0900000000",
                    ["__RequestVerificationToken"] = token
                }));

                async Task AssertStaysWithMessage(HttpResponseMessage response, string message)
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);   // 留在註冊頁，沒有導向登入頁
                    Assert.Contains(message, System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
                }

                int CountByName(string prefix) => TestDatabase.Scalar($"SELECT COUNT(*) FROM member WHERE userName LIKE '{prefix}%' AND @EquipmentId = 0", 0);

                // 第 1 次：成功建立。
                var first = await Register(baseName, email);
                Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
                Assert.Equal(1, CountByName(baseName));

                // 第 2 次：帳號重複。
                await AssertStaysWithMessage(await Register(baseName, baseName + "x@example.invalid"), "這個帳號名稱已經有人使用");
                // 第 3 次：email 重複（大小寫不同）。
                await AssertStaysWithMessage(await Register(baseName + "b", email.ToUpperInvariant()), "這個電子郵件已經註冊過");
                // 第 4 次：帳號超過 20 字（資料表欄位上限），在表單驗證就擋下並說明。
                await AssertStaysWithMessage(await Register(baseName + "_too_long_name", baseName + "y@example.invalid"), "帳號最多 20 個字元");
                // 第 5 次：帳號含中文（varchar 欄位存不了，會變成問號），也在表單驗證擋下。
                await AssertStaysWithMessage(await Register("rgd中文", baseName + "z@example.invalid"), "帳號只能使用英文字母");
                Assert.Equal(1, CountByName(baseName));

                // 第 6 ~ 10 次仍在額度內；第 11 次被限流。
                for (var i = 6; i <= 10; i++)
                {
                    var allowed = await Register(baseName, email);
                    Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
                }
                var limited = await Register(baseName + "c", baseName + "c@example.invalid");
                Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
                Assert.Contains("嘗試次數過多", await limited.Content.ReadAsStringAsync());
                Assert.Equal(1, CountByName(baseName));

                // 換一個來源 IP 不受影響（額度是依 IP 計算）。
                // 這裡故意不帶防偽 token：沒被限流的話會被 CSRF 擋下導回首頁（302），不會是 429，也不會建立帳號。
                var other = NewClient(withApiHeader: false);
                var otherResponse = await other.PostAsync("/Home/addAccount", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["UserName"] = baseName + "d",
                    ["Password"] = "RegTest!123",
                    ["Age"] = "25"
                }));
                Assert.Equal(HttpStatusCode.Redirect, otherResponse.StatusCode);
            }
            finally
            {
                using var connection = new SqlConnection(TestDatabase.ConnectionString);
                connection.Open();
                using var command = new SqlCommand("DELETE FROM member WHERE userName LIKE @Prefix", connection);
                command.Parameters.AddWithValue("@Prefix", baseName + "%");
                command.ExecuteNonQuery();
            }
        }

        [Fact]
        public async Task 一般頁面未登入_導向登入頁()
        {
            var client = NewClient();
            var response = await client.GetAsync("/Equipment/Index");
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

            // 登入頁是網站的預設路由，所以轉址網址可能是「/」；跟著轉址，確認最後顯示的是登入表單。
            var loginPage = await client.GetAsync(response.Headers.Location);
            Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
            Assert.Contains("name=\"Password\"", await loginPage.Content.ReadAsStringAsync());
        }

        // 模擬頁面上的 AJAX：先打開頁面取得 <meta name="csrf-token">，再帶在標頭裡送出。
        private static async Task<HttpResponseMessage> PostWithPageToken(HttpClient client, string pagePath, string postPath, Dictionary<string, string> form)
        {
            var html = await client.GetStringAsync(pagePath);
            var match = System.Text.RegularExpressions.Regex.Match(html, "<meta name=\"csrf-token\" content=\"([^\"]+)\"");
            Assert.True(match.Success, "頁面上找不到 csrf-token");

            var request = new HttpRequestMessage(HttpMethod.Post, postPath) { Content = new FormUrlEncodedContent(form) };
            request.Headers.Add("RequestVerificationToken", System.Net.WebUtility.HtmlDecode(match.Groups[1].Value));
            return await client.SendAsync(request);
        }

        // 每個 client 帶不同的來源 IP（CF-Connecting-IP），避免所有測試共用同一個登入限流額度（每分鐘 10 次）。
        private HttpClient NewClient(bool withApiHeader = true)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", "10.0.0." + Interlocked.Increment(ref _clientCounter));
            if (withApiHeader)
            {
                client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");   // /api 的 CSRF 防護標頭
            }
            return client;
        }

        private static int _clientCounter;

        // 不經過 client 的 Cookie 容器，直接帶指定的 Cookie 送請求（模擬被複製走的 Cookie）。
        private async Task<HttpResponseMessage> SendWithCookie(string cookie, string path)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            return await client.GetAsync(path);
        }

        private static bool IsActive(int userId)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT isActive FROM member WHERE id = @Id", connection);
            command.Parameters.AddWithValue("@Id", userId);
            return (bool)command.ExecuteScalar()!;
        }

        private static int GetUserId(string userName)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT id FROM member WHERE userName = @UserName", connection);
            command.Parameters.AddWithValue("@UserName", userName);
            return (int)command.ExecuteScalar()!;
        }

        // 登入並回傳認證 Cookie 的 Set-Cookie 標頭。
        private static async Task<string> Login(HttpClient client, string userName)
        {
            var response = await client.PostAsJsonAsync("/api/account/login", new { userName, password = Password });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return response.Headers.GetValues("Set-Cookie").Single(header => header.StartsWith(".SmartCommunity.Auth=", StringComparison.Ordinal));
        }

        private static string CookieValue(string setCookieHeader)
        {
            return setCookieHeader.Split(';')[0];
        }

        // current-user 不管有沒有登入都回 200，要看內容的 isLoggedIn 才知道是否仍在登入狀態。
        private static async Task<bool> IsLoggedIn(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await ReadJson(response)).GetProperty("isLoggedIn").GetBoolean();
        }

        private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
        {
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        }

        // 建立測試帳號（密碼用舊版明碼格式，登入時網站會自動升級成雜湊，所以每次都重建）。
        private static void CreateAccount(string userName, string role)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                DELETE FROM member WHERE userName = @UserName;
                INSERT INTO member(userName, password, age, email, phone, role, isActive)
                VALUES(@UserName, @Password, 30, @Email, '0900000000', @Role, 1);", connection);
            command.Parameters.AddWithValue("@UserName", userName);
            command.Parameters.AddWithValue("@Password", Password);
            command.Parameters.AddWithValue("@Email", userName + "@example.invalid");
            command.Parameters.AddWithValue("@Role", role);
            command.ExecuteNonQuery();
        }

        // 啟動整個網站：連到測試資料庫、不寄信；測試用 http，所以關閉 Cookie 的 Secure 強制。
        public sealed class SiteFactory : WebApplicationFactory<Program>
        {
            protected override void ConfigureWebHost(IWebHostBuilder builder)
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("ConnectionStrings:Default", TestDatabase.ConnectionString);
                builder.UseSetting("PasswordResetEmail:EnablePythonBridge", "false");
                builder.UseSetting("Authentication:CookieSecure", "false");
            }
        }
    }
}
