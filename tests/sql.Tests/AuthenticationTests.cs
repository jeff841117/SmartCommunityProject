using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace sql.Tests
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
            Assert.Equal(HttpStatusCode.OK, (await SendWithCookie(cookie, "/api/account/current-user")).StatusCode);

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
            var toggle = await manager.PostAsync("/Home/ToggleAccountStatus", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = GetUserId("auth_test_user").ToString(),
                ["isActive"] = "false"
            }));
            Assert.True((await ReadJson(toggle)).GetProperty("success").GetBoolean());

            Assert.Equal(HttpStatusCode.Unauthorized, (await SendWithCookie(memberCookie, "/api/reservations/me")).StatusCode);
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

        // 每個 client 帶不同的來源 IP（CF-Connecting-IP），避免所有測試共用同一個登入限流額度（每分鐘 10 次）。
        private HttpClient NewClient()
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", "10.0.0." + Interlocked.Increment(ref _clientCounter));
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
