using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SmartCommunity.Tests
{
    // 住戶／房號的 HTTP 端到端測試：實際啟動網站，用和頁面、Swagger 相同的方式呼叫。
    // 驗證：權限由後端擋（未登入 401、住戶 403）、API 能完成頁面上的每個操作、錯誤訊息是中文、頁面能正常打開。
    // 業務規則的細節在 HouseholdServiceTests。
    [Collection("Database")]
    public class HouseholdApiTests : IClassFixture<AuthenticationTests.SiteFactory>
    {
        private const string Password = "HouseholdApi!1";
        private static int _clientCounter;
        private readonly AuthenticationTests.SiteFactory _factory;

        public HouseholdApiTests(AuthenticationTests.SiteFactory factory)
        {
            _factory = factory;
            Execute(@"
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;");
            CreateAccount("hh_api_manager", "manager");
            CreateAccount("hh_api_user", "user");
            CreateAccount("hh_api_user2", "user");
        }

        [Fact]
        public async Task 住戶管理API_未登入401_住戶403_管理員200()
        {
            var anonymous = NewClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/households")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/households/me")).StatusCode);

            var member = NewClient();
            await Login(member, "hh_api_user");
            var forbidden = await member.GetAsync("/api/households");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("您沒有管理員權限。", (await ReadJson(forbidden)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync("/api/households", new { building = "A", floor = "1", unit = "1" })).StatusCode);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Households"));

            var manager = NewClient();
            await Login(manager, "hh_api_manager");
            Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/api/households")).StatusCode);
        }

        [Fact]
        public async Task 管理員透過API_建立戶別_加入成員_指定戶長_住戶查得到自己的戶別()
        {
            var manager = NewClient();
            await Login(manager, "hh_api_manager");

            var created = await manager.PostAsJsonAsync("/api/households", new { building = "a", floor = "5F", unit = "2" });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var createdJson = await ReadJson(created);
            Assert.Equal("已新增 A 棟 5F-2。", createdJson.GetProperty("message").GetString());
            var householdId = createdJson.GetProperty("data").GetProperty("id").GetInt32();

            var added = await ReadJson(await manager.PostAsJsonAsync($"/api/households/{householdId}/members", new { userName = "hh_api_user" }));
            var userId = added.GetProperty("data").GetProperty("members")[0].GetProperty("userId").GetInt32();
            await manager.PostAsJsonAsync($"/api/households/{householdId}/members", new { userName = "hh_api_user2" });

            var head = await manager.PostAsJsonAsync($"/api/households/{householdId}/head", new { userId });
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);

            // 列表：成員數與戶長。
            var list = (await ReadJson(await manager.GetAsync("/api/households?building=A"))).GetProperty("data");
            Assert.Equal(1, list.GetProperty("totalCount").GetInt32());
            var row = list.GetProperty("items")[0];
            Assert.Equal("A 棟 5F-2", row.GetProperty("label").GetString());
            Assert.Equal(2, row.GetProperty("memberCount").GetInt32());
            Assert.Equal("hh_api_user", row.GetProperty("headUserName").GetString());

            // 住戶自己：戶長看得到成員名單，但沒有聯絡方式。
            var member = NewClient();
            await Login(member, "hh_api_user");
            var mine = (await ReadJson(await member.GetAsync("/api/households/me"))).GetProperty("data");
            Assert.Equal("A 棟 5F-2", mine.GetProperty("label").GetString());
            Assert.True(mine.GetProperty("isHouseholdHead").GetBoolean());
            Assert.Equal(2, mine.GetProperty("members").GetArrayLength());
            Assert.False(mine.GetProperty("members")[0].TryGetProperty("email", out _));

            // 移出成員（DELETE）。
            var removed = await manager.DeleteAsync($"/api/households/{householdId}/members/{userId}");
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            Assert.Equal(1, (await ReadJson(removed)).GetProperty("data").GetProperty("members").GetArrayLength());
        }

        [Fact]
        public async Task 違反規則時_API回400與中文訊息()
        {
            var manager = NewClient();
            await Login(manager, "hh_api_manager");
            await manager.PostAsJsonAsync("/api/households", new { building = "A", floor = "5", unit = "2" });

            var duplicate = await manager.PostAsJsonAsync("/api/households", new { building = "A", floor = "5", unit = "2" });
            Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
            var json = await ReadJson(duplicate);
            Assert.False(json.GetProperty("success").GetBoolean());
            Assert.Equal("A 棟 5F-2 已經建立過了，同一個門牌不能重複。", json.GetProperty("message").GetString());

            // 沒帶內容也回中文訊息，不是系統錯誤。
            var empty = await manager.PostAsync("/api/households", JsonContent.Create<object?>(null));
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            Assert.Equal("請填寫棟別、樓層與門牌。", (await ReadJson(empty)).GetProperty("message").GetString());

            var missing = await manager.GetAsync("/api/households/999999");
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("找不到這一戶，請重新整理頁面。", (await ReadJson(missing)).GetProperty("message").GetString());
        }

        [Fact]
        public async Task 寫入API缺少X_Requested_With標頭_被拒絕()
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "hh_api_manager", withHeader: true);

            var response = await manager.PostAsJsonAsync("/api/households", new { building = "A", floor = "1", unit = "1" });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Households"));
        }

        [Fact]
        public async Task 住戶管理頁_管理員可開_住戶被導回預約頁_我的住戶頁所有登入者可開()
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "hh_api_manager", withHeader: true);
            var page = await manager.GetAsync("/Households/Index");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("住戶管理", html);
            Assert.Contains("href=\"/Households/Index\"", html);

            var member = NewClient(withApiHeader: false);
            await Login(member, "hh_api_user", withHeader: true);
            var denied = await member.GetAsync("/Households/Index");
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            // 導向網址是完整網址（http://localhost/...），只比對路徑。
            Assert.Equal("/Equipment/Reservation", new Uri(new Uri("http://localhost"), denied.Headers.Location!).AbsolutePath);

            var mine = await member.GetAsync("/Households/Mine");
            Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
            var mineHtml = System.Net.WebUtility.HtmlDecode(await mine.Content.ReadAsStringAsync());
            Assert.Contains("尚未綁定戶別", mineHtml);
            Assert.DoesNotContain("管理功能", mineHtml);   // 住戶的側邊欄沒有管理功能

            var anonymous = NewClient(withApiHeader: false);
            var login = await anonymous.GetAsync("/Households/Mine");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Contains("/Account/Login", login.Headers.Location!.OriginalString);
        }

        [Fact]
        public async Task 側邊欄順序固定_每個頁面都一樣()
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "hh_api_manager", withHeader: true);

            string[]? expected = null;
            foreach (var path in new[] { "/Home/Index", "/Households/Index", "/Equipment/Index", "/Equipment/ReservationDashboard",
                                         "/Announcements/Manage", "/Parcels/Manage", "/Bills/Manage", "/Home/AdminActionLogs", "/Announcements/Index",
                                         "/Equipment/Reservation", "/Equipment/MyReservations", "/Households/Mine", "/Parcels/Mine", "/Bills/Mine" })
            {
                var html = System.Net.WebUtility.HtmlDecode(await manager.GetStringAsync(path));
                var links = System.Text.RegularExpressions.Regex.Matches(html, "class=\"portal-nav-link[^\"]*\" href=\"([^\"]+)\"")
                    .Select(m => m.Groups[1].Value)
                    .ToArray();
                expected ??= links;
                Assert.Equal(expected, links);
            }

            Assert.Equal(new[]
            {
                "/Home/Index", "/Households/Index", "/Equipment/Index", "/Equipment/ReservationDashboard", "/Announcements/Manage",
                "/Parcels/Manage", "/Bills/Manage", "/Home/AdminActionLogs", "/Announcements/Index", "/Equipment/Reservation",
                "/Equipment/MyReservations", "/Households/Mine", "/Parcels/Mine", "/Bills/Mine"
            }, expected);
        }

        private HttpClient NewClient(bool withApiHeader = true)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", "10.0.1." + Interlocked.Increment(ref _clientCounter));
            if (withApiHeader)
            {
                client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
            }
            return client;
        }

        // 登入 API 也是 POST，必須帶 X-Requested-With；沒有預設標頭的 client 在這裡單獨加上。
        private static async Task Login(HttpClient client, string userName, bool withHeader = false)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/account/login")
            {
                Content = JsonContent.Create(new { userName, password = Password })
            };
            if (withHeader)
            {
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            }

            var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
        {
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        }

        private static void CreateAccount(string userName, string role)
        {
            Execute($@"
                DELETE FROM member WHERE userName = N'{userName}';
                INSERT INTO member(userName, password, age, email, phone, role, isActive)
                VALUES(N'{userName}', N'{Password}', 30, N'{userName}@example.invalid', N'0900000000', N'{role}', 1);");
        }

        private static void Execute(string sql)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.ExecuteNonQuery();
        }

        private static int Scalar(string sql)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }
}
