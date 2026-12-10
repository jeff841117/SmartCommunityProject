using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SmartCommunity.Tests
{
    // 快遞的 HTTP 端到端測試：實際啟動網站，用和頁面、Swagger 相同的方式呼叫。
    // 驗證：權限由後端擋（未登入 401、住戶呼叫管理 API 403、住戶開管理頁被導回）、
    // 同戶成員在 API、頁面、側邊欄、首頁都看到待領取件數，其他戶看不到、錯誤訊息是中文、CSV 匯出。
    // 業務規則的細節在 ParcelServiceTests。
    [Collection("Database")]
    public class ParcelApiTests : IClassFixture<AuthenticationTests.SiteFactory>
    {
        private const string Password = "ParcelApi!1";
        private static int _clientCounter;
        private readonly AuthenticationTests.SiteFactory _factory;
        private readonly int _householdA;

        public ParcelApiTests(AuthenticationTests.SiteFactory factory)
        {
            _factory = factory;
            Execute(@"
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;");
            CreateAccount("pcl_api_manager", "manager");
            CreateAccount("pcl_api_a1", "user");
            CreateAccount("pcl_api_a2", "user");
            CreateAccount("pcl_api_b", "user");

            // A 棟 5F-2 兩位成員、B 棟 3F-1 一位成員。
            Execute(@"
                INSERT INTO Households(Building, Floor, Unit, IsActive, CreatedAt) VALUES(N'A', N'5', N'2', 1, GETDATE()), (N'B', N'3', N'1', 1, GETDATE());
                UPDATE member SET HouseholdId = (SELECT Id FROM Households WHERE Building = N'A') WHERE userName IN (N'pcl_api_a1', N'pcl_api_a2');
                UPDATE member SET HouseholdId = (SELECT Id FROM Households WHERE Building = N'B') WHERE userName = N'pcl_api_b';");
            _householdA = Scalar("SELECT Id FROM Households WHERE Building = N'A'");
        }

        [Fact]
        public async Task 快遞管理API_未登入401_住戶403_管理員200()
        {
            var anonymous = NewClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/parcels")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/parcels/mine")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/parcels/export")).StatusCode);

            var resident = NewClient();
            await Login(resident, "pcl_api_a1");
            var forbidden = await resident.GetAsync("/api/admin/parcels");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("您沒有管理員權限。", (await ReadJson(forbidden)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await resident.PostAsJsonAsync("/api/admin/parcels", NewParcel(_householdA))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await resident.GetAsync("/api/admin/parcels/export")).StatusCode);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Parcels"));

            var manager = NewClient();
            await Login(manager, "pcl_api_manager");
            Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/api/admin/parcels")).StatusCode);
            var households = (await ReadJson(await manager.GetAsync("/api/admin/parcels/households"))).GetProperty("data");
            Assert.Equal(new[] { "A 棟 5F-2", "B 棟 3F-1" }, households.EnumerateArray().Select(h => h.GetProperty("label").GetString()).ToArray());
        }

        [Fact]
        public async Task 登記A棟5F2的快遞_兩位成員在API頁面側邊欄首頁都看到_B棟看不到()
        {
            var manager = NewClient();
            await Login(manager, "pcl_api_manager");
            var created = await manager.PostAsJsonAsync("/api/admin/parcels", NewParcel(_householdA, description: "紙箱一件"));
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var body = await ReadJson(created);
            Assert.Equal("已登記 A 棟 5F-2 的快遞。", body.GetProperty("message").GetString());
            Assert.Equal("待領取", body.GetProperty("data").GetProperty("statusText").GetString());

            foreach (var member in new[] { "pcl_api_a1", "pcl_api_a2" })
            {
                var resident = NewClient(withApiHeader: false);
                await Login(resident, member, withHeader: true);
                var mine = (await ReadJson(await resident.GetAsync("/api/parcels/mine"))).GetProperty("data");
                Assert.Equal(1, mine.GetProperty("pendingCount").GetInt32());
                Assert.Equal("紙箱一件", Assert.Single(mine.GetProperty("parcels").GetProperty("items").EnumerateArray()).GetProperty("description").GetString());
                Assert.Equal(1, (await ReadJson(await resident.GetAsync("/api/parcels/mine/pending-count"))).GetProperty("data").GetInt32());

                var page = System.Net.WebUtility.HtmlDecode(await resident.GetStringAsync("/Parcels/Mine"));
                Assert.Contains("紙箱一件", page);
                Assert.Contains("1 件", page);
                Assert.Contains("aria-label=\"待領取 1 件\"", page);

                var home = System.Net.WebUtility.HtmlDecode(await resident.GetStringAsync("/Equipment/Reservation"));
                Assert.Contains("parcel-reminder", home);
                Assert.Contains("aria-label=\"待領取 1 件\"", home);
            }

            var other = NewClient(withApiHeader: false);
            await Login(other, "pcl_api_b", withHeader: true);
            Assert.Equal(0, (await ReadJson(await other.GetAsync("/api/parcels/mine"))).GetProperty("data").GetProperty("pendingCount").GetInt32());
            var otherPage = System.Net.WebUtility.HtmlDecode(await other.GetStringAsync("/Parcels/Mine"));
            Assert.DoesNotContain("紙箱一件", otherPage);
            Assert.Contains("目前沒有快遞紀錄", otherPage);
            Assert.DoesNotContain("parcel-reminder", await other.GetStringAsync("/Equipment/Reservation"));
        }

        [Fact]
        public async Task 已領取的快遞改成退回_API回400與中文訊息()
        {
            var manager = NewClient();
            await Login(manager, "pcl_api_manager");
            var id = (await ReadJson(await manager.PostAsJsonAsync("/api/admin/parcels", NewParcel(_householdA)))).GetProperty("data").GetProperty("id").GetInt32();

            var pickup = await manager.PostAsJsonAsync($"/api/admin/parcels/{id}/pickup", new { pickedUpBy = "本人" });
            Assert.Equal(HttpStatusCode.OK, pickup.StatusCode);
            Assert.Equal("已將 A 棟 5F-2 的快遞標記為已領取。", (await ReadJson(pickup)).GetProperty("message").GetString());

            var returned = await manager.PostAsJsonAsync($"/api/admin/parcels/{id}/return", new { reason = "超過期限" });
            Assert.Equal(HttpStatusCode.BadRequest, returned.StatusCode);
            Assert.Equal("這件快遞已經領取，不能再改成退回。", (await ReadJson(returned)).GetProperty("message").GetString());
            Assert.Equal("已領取", (await ReadJson(await manager.GetAsync($"/api/admin/parcels/{id}"))).GetProperty("data").GetProperty("statusText").GetString());
        }

        [Fact]
        public async Task 違反規則時_API回400與中文訊息()
        {
            var manager = NewClient();
            await Login(manager, "pcl_api_manager");

            var empty = await manager.PostAsync("/api/admin/parcels", JsonContent.Create<object?>(null));
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            Assert.Equal("請選擇收件的戶別。", (await ReadJson(empty)).GetProperty("message").GetString());

            var noCarrier = await manager.PostAsJsonAsync("/api/admin/parcels", NewParcel(_householdA, carrier: ""));
            Assert.Equal("請填寫物流業者。", (await ReadJson(noCarrier)).GetProperty("message").GetString());

            var missing = await manager.PostAsJsonAsync("/api/admin/parcels/999999/pickup", new { pickedUpBy = "本人" });
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("找不到這件快遞，請重新整理頁面。", (await ReadJson(missing)).GetProperty("message").GetString());
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Parcels"));
        }

        [Fact]
        public async Task 寫入API缺少X_Requested_With標頭_被拒絕()
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "pcl_api_manager", withHeader: true);

            var response = await manager.PostAsJsonAsync("/api/admin/parcels", NewParcel(_householdA));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Parcels"));
        }

        [Fact]
        public async Task 快遞管理頁_管理員可開_住戶被導回預約頁_我的快遞所有登入者可開()
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "pcl_api_manager", withHeader: true);
            var page = await manager.GetAsync("/Parcels/Manage?Status=1&ReceivedFrom=2026-12-01");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = System.Net.WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());
            Assert.Contains("快遞管理", html);
            // 匯出 CSV 的連結帶著目前的篩選條件。
            Assert.Contains("/api/admin/parcels/export?Status=1&ReceivedFrom=2026-12-01", html);

            var resident = NewClient(withApiHeader: false);
            await Login(resident, "pcl_api_a1", withHeader: true);
            var denied = await resident.GetAsync("/Parcels/Manage");
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal("/Equipment/Reservation", new Uri(new Uri("http://localhost"), denied.Headers.Location!).AbsolutePath);
            Assert.Equal(HttpStatusCode.OK, (await resident.GetAsync("/Parcels/Mine")).StatusCode);

            var anonymous = NewClient(withApiHeader: false);
            var login = await anonymous.GetAsync("/Parcels/Mine");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Contains("/Account/Login", login.Headers.Location!.OriginalString);
        }

        [Fact]
        public async Task 匯出CSV_管理員可下載_內容是UTF8與中文標題()
        {
            var manager = NewClient();
            await Login(manager, "pcl_api_manager");
            await manager.PostAsJsonAsync("/api/admin/parcels", NewParcel(_householdA, description: "<script>alert(1)</script>"));

            var response = await manager.GetAsync($"/api/admin/parcels/export?HouseholdId={_householdA}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
            Assert.StartsWith("parcels-", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.Contains("編號,戶別,物流業者", text);
            Assert.Contains("\"A 棟 5F-2\"", text);
        }

        [Fact]
        public async Task 品項的HTML特殊字元_以文字顯示_不會被執行()
        {
            var manager = NewClient();
            await Login(manager, "pcl_api_manager");
            await manager.PostAsJsonAsync("/api/admin/parcels", NewParcel(_householdA, description: "<script>alert(1)</script>"));

            var resident = NewClient(withApiHeader: false);
            await Login(resident, "pcl_api_a1", withHeader: true);
            var html = await resident.GetStringAsync("/Parcels/Mine");
            Assert.DoesNotContain("<script>alert(1)</script>", html);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);

            var managerPage = NewClient(withApiHeader: false);
            await Login(managerPage, "pcl_api_manager", withHeader: true);
            Assert.DoesNotContain("<script>alert(1)</script>", await managerPage.GetStringAsync("/Parcels/Manage"));
        }

        private static object NewParcel(int householdId, string carrier = "黑貓宅急便", string description = "紙箱一件") => new
        {
            householdId,
            carrier,
            trackingNumber = (string?)null,
            description,
            receivedAt = (DateTime?)null
        };

        private HttpClient NewClient(bool withApiHeader = true)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", "10.0.3." + Interlocked.Increment(ref _clientCounter));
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
