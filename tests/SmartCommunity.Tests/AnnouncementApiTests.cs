using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SmartCommunity.Tests
{
    // 公告的 HTTP 端到端測試：實際啟動網站，用和頁面、Swagger 相同的方式呼叫。
    // 驗證：權限由後端擋（未登入 401、住戶呼叫管理 API 403）、B 棟住戶在頁面與 API 都看不到 A 棟公告、
    // 緊急公告出現在住戶首頁、錯誤訊息是中文。時間相關規則在 AnnouncementServiceTests（用假時鐘）。
    [Collection("Database")]
    public class AnnouncementApiTests : IClassFixture<AuthenticationTests.SiteFactory>
    {
        private const string Password = "AnnouncementApi!1";
        private static int _clientCounter;
        private readonly AuthenticationTests.SiteFactory _factory;

        public AnnouncementApiTests(AuthenticationTests.SiteFactory factory)
        {
            _factory = factory;
            Execute(@"
                DELETE FROM AnnouncementTargets;
                DELETE FROM Announcements;
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;");
            CreateAccount("ann_api_manager", "manager");
            CreateAccount("ann_api_a", "user");
            CreateAccount("ann_api_b", "user");

            // A 棟、B 棟各一戶，兩位住戶各自加入。
            Execute(@"
                INSERT INTO Households(Building, Floor, Unit, IsActive, CreatedAt) VALUES(N'A', N'5', N'2', 1, GETDATE()), (N'B', N'3', N'1', 1, GETDATE());
                UPDATE member SET HouseholdId = (SELECT Id FROM Households WHERE Building = N'A') WHERE userName = N'ann_api_a';
                UPDATE member SET HouseholdId = (SELECT Id FROM Households WHERE Building = N'B') WHERE userName = N'ann_api_b';");
        }

        [Fact]
        public async Task 公告管理API_未登入401_住戶403_管理員200()
        {
            var anonymous = NewClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/announcements")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/announcements")).StatusCode);

            var resident = NewClient();
            await Login(resident, "ann_api_a");
            var forbidden = await resident.GetAsync("/api/admin/announcements");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("您沒有管理員權限。", (await ReadJson(forbidden)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await resident.PostAsJsonAsync("/api/admin/announcements", NewAnnouncement("偷發公告"))).StatusCode);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Announcements"));

            var manager = NewClient();
            await Login(manager, "ann_api_manager");
            Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/api/admin/announcements")).StatusCode);
            var buildings = (await ReadJson(await manager.GetAsync("/api/admin/announcements/target-buildings"))).GetProperty("data");
            Assert.Equal(new[] { "A", "B" }, buildings.EnumerateArray().Select(b => b.GetString()).ToArray());
        }

        [Fact]
        public async Task 指定A棟的公告_B棟住戶在頁面與API都看不到()
        {
            var manager = NewClient();
            await Login(manager, "ann_api_manager");
            var created = await manager.PostAsJsonAsync("/api/admin/announcements", NewAnnouncement("A 棟電梯保養", buildings: new[] { "A" }));
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            Assert.Equal("已發布公告。", (await ReadJson(created)).GetProperty("message").GetString());

            var residentA = NewClient();
            await Login(residentA, "ann_api_a");
            var listA = (await ReadJson(await residentA.GetAsync("/api/announcements"))).GetProperty("data").GetProperty("items");
            Assert.Equal("A 棟電梯保養", Assert.Single(listA.EnumerateArray()).GetProperty("title").GetString());
            Assert.Contains("A 棟電梯保養", System.Net.WebUtility.HtmlDecode(await residentA.GetStringAsync("/Announcements/Index")));

            var residentB = NewClient();
            await Login(residentB, "ann_api_b");
            Assert.Equal(0, (await ReadJson(await residentB.GetAsync("/api/announcements"))).GetProperty("data").GetProperty("totalCount").GetInt32());
            var pageB = System.Net.WebUtility.HtmlDecode(await residentB.GetStringAsync("/Announcements/Index"));
            Assert.DoesNotContain("A 棟電梯保養", pageB);
            Assert.Contains("目前沒有公告", pageB);
        }

        [Fact]
        public async Task 緊急公告_出現在住戶首頁的醒目提示_下架後消失()
        {
            var manager = NewClient();
            await Login(manager, "ann_api_manager");
            var created = await ReadJson(await manager.PostAsJsonAsync("/api/admin/announcements", NewAnnouncement("全區停水", category: 4)));
            var id = created.GetProperty("data").GetProperty("id").GetInt32();

            var resident = NewClient(withApiHeader: false);
            await Login(resident, "ann_api_b", withHeader: true);
            var home = System.Net.WebUtility.HtmlDecode(await resident.GetStringAsync("/Equipment/Reservation"));
            Assert.Contains("announcement-emergency", home);
            Assert.Contains("全區停水", home);

            var withdraw = await manager.PostAsync($"/api/admin/announcements/{id}/withdraw", null);
            Assert.Equal(HttpStatusCode.OK, withdraw.StatusCode);
            Assert.DoesNotContain("全區停水", System.Net.WebUtility.HtmlDecode(await resident.GetStringAsync("/Equipment/Reservation")));
        }

        [Fact]
        public async Task 違反規則時_API回400與中文訊息()
        {
            var manager = NewClient();
            await Login(manager, "ann_api_manager");

            var empty = await manager.PostAsync("/api/admin/announcements", JsonContent.Create<object?>(null));
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            Assert.Equal("請填寫公告標題。", (await ReadJson(empty)).GetProperty("message").GetString());

            var unknownBuilding = await manager.PostAsJsonAsync("/api/admin/announcements", NewAnnouncement("x", buildings: new[] { "Z" }));
            Assert.Equal(HttpStatusCode.BadRequest, unknownBuilding.StatusCode);
            Assert.Equal("「Z」棟目前沒有任何啟用中的戶別，請重新選擇發送對象。", (await ReadJson(unknownBuilding)).GetProperty("message").GetString());

            var missing = await manager.PutAsJsonAsync("/api/admin/announcements/999999", NewAnnouncement("x"));
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("找不到這則公告，請重新整理頁面。", (await ReadJson(missing)).GetProperty("message").GetString());
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Announcements"));
        }

        [Fact]
        public async Task 寫入API缺少X_Requested_With標頭_被拒絕()
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "ann_api_manager", withHeader: true);

            var response = await manager.PostAsJsonAsync("/api/admin/announcements", NewAnnouncement("x"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Announcements"));
        }

        [Fact]
        public async Task 公告管理頁_管理員可開_住戶被導回預約頁_社區公告頁所有登入者可開()
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "ann_api_manager", withHeader: true);
            var page = await manager.GetAsync("/Announcements/Manage");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("公告管理", System.Net.WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync()));

            var resident = NewClient(withApiHeader: false);
            await Login(resident, "ann_api_a", withHeader: true);
            var denied = await resident.GetAsync("/Announcements/Manage");
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal("/Equipment/Reservation", new Uri(new Uri("http://localhost"), denied.Headers.Location!).AbsolutePath);
            Assert.Equal(HttpStatusCode.OK, (await resident.GetAsync("/Announcements/Index")).StatusCode);

            var anonymous = NewClient(withApiHeader: false);
            var login = await anonymous.GetAsync("/Announcements/Index");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Contains("/Account/Login", login.Headers.Location!.OriginalString);
        }

        [Fact]
        public async Task 公告內容的HTML特殊字元_以文字顯示_不會被執行()
        {
            var manager = NewClient();
            await Login(manager, "ann_api_manager");
            await manager.PostAsJsonAsync("/api/admin/announcements", NewAnnouncement("<script>alert(1)</script>"));

            var resident = NewClient(withApiHeader: false);
            await Login(resident, "ann_api_a", withHeader: true);
            var html = await resident.GetStringAsync("/Announcements/Index");
            Assert.DoesNotContain("<script>alert(1)</script>", html);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        }

        private static object NewAnnouncement(string title, int category = 1, string[]? buildings = null) => new
        {
            title,
            content = title + "\n第二行",
            category,
            isPinned = false,
            publishAt = (DateTime?)null,
            expireAt = (DateTime?)null,
            buildings = buildings ?? Array.Empty<string>()
        };

        private HttpClient NewClient(bool withApiHeader = true)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", "10.0.2." + Interlocked.Increment(ref _clientCounter));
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
