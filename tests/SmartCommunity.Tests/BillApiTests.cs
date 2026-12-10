using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SmartCommunity.Tests
{
    // 帳單的 HTTP 端到端測試：實際啟動網站，用和頁面、Swagger 相同的方式呼叫。
    // 驗證：權限由後端擋（未登入 401、住戶呼叫管理 API 403、住戶開管理頁被導回）、
    // 批次產生的訊息、同戶成員在 API／頁面／側邊欄看到未繳，其他戶看不到、逾期在頁面與 API 都標示、錯誤訊息是中文、CSV。
    // 業務規則的細節（金額、並行、逾期日期）在 BillServiceTests。
    [Collection("Database")]
    public class BillApiTests : IClassFixture<AuthenticationTests.SiteFactory>
    {
        private const string Password = "BillApi!1";
        private static int _clientCounter;
        private readonly AuthenticationTests.SiteFactory _factory;
        private readonly int _householdA;

        public BillApiTests(AuthenticationTests.SiteFactory factory)
        {
            _factory = factory;
            Execute(@"
                DELETE FROM Parcels;
                DELETE FROM Bills;
                UPDATE member SET HouseholdId = NULL, IsHouseholdHead = 0 WHERE HouseholdId IS NOT NULL;
                DELETE FROM Households;");
            CreateAccount("bil_api_manager", "manager");
            CreateAccount("bil_api_a1", "user");
            CreateAccount("bil_api_a2", "user");
            CreateAccount("bil_api_b", "user");

            // A 棟 5F-2 兩位成員、B 棟 3F-1 一位成員。
            Execute(@"
                INSERT INTO Households(Building, Floor, Unit, IsActive, CreatedAt) VALUES(N'A', N'5', N'2', 1, GETDATE()), (N'B', N'3', N'1', 1, GETDATE());
                UPDATE member SET HouseholdId = (SELECT Id FROM Households WHERE Building = N'A') WHERE userName IN (N'bil_api_a1', N'bil_api_a2');
                UPDATE member SET HouseholdId = (SELECT Id FROM Households WHERE Building = N'B') WHERE userName = N'bil_api_b';");
            _householdA = Scalar("SELECT Id FROM Households WHERE Building = N'A'");
        }

        [Fact]
        public async Task 帳單管理API_未登入401_住戶403_管理員200()
        {
            var anonymous = NewClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/bills")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/bills/mine")).StatusCode);

            var resident = NewClient();
            await Login(resident, "bil_api_a1");
            var forbidden = await resident.GetAsync("/api/admin/bills");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("您沒有管理員權限。", (await ReadJson(forbidden)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await resident.PostAsJsonAsync("/api/admin/bills/management-fees", Batch("2027-01", 1500m))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await resident.PostAsJsonAsync("/api/admin/bills", Single(_householdA, 100m))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await resident.GetAsync("/api/admin/bills/export")).StatusCode);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Bills"));

            var manager = NewClient();
            await Login(manager, "bil_api_manager");
            Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/api/admin/bills")).StatusCode);
            var households = (await ReadJson(await manager.GetAsync("/api/admin/bills/households"))).GetProperty("data");
            Assert.Equal(new[] { "A 棟 5F-2", "B 棟 3F-1" }, households.EnumerateArray().Select(h => h.GetProperty("label").GetString()).ToArray());
        }

        [Fact]
        public async Task 批次產生管理費_兩位成員看到未繳_其他戶只看到自己的_重複產生全部略過()
        {
            var manager = NewClient();
            await Login(manager, "bil_api_manager");
            var created = await manager.PostAsJsonAsync("/api/admin/bills/management-fees", Batch("2027-01", 1500m));
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var body = await ReadJson(created);
            Assert.Equal("已產生 2027-01 管理費，共 2 戶。", body.GetProperty("message").GetString());
            Assert.Equal(2, body.GetProperty("data").GetProperty("createdCount").GetInt32());

            var again = await ReadJson(await manager.PostAsJsonAsync("/api/admin/bills/management-fees", Batch("2027-01", 1500m)));
            Assert.Equal("已產生 2027-01 管理費：新增 0 戶，2 戶已經有這一期的管理費，已略過。", again.GetProperty("message").GetString());
            Assert.Equal(2, Scalar("SELECT COUNT(*) FROM Bills"));

            await manager.PostAsJsonAsync("/api/admin/bills", Single(_householdA, 320.5m, billType: 2));

            foreach (var member in new[] { "bil_api_a1", "bil_api_a2" })
            {
                var resident = NewClient(withApiHeader: false);
                await Login(resident, member, withHeader: true);
                var mine = (await ReadJson(await resident.GetAsync("/api/bills/mine"))).GetProperty("data");
                Assert.Equal(2, mine.GetProperty("unpaidCount").GetInt32());
                Assert.Equal(1820.5m, mine.GetProperty("unpaidTotal").GetDecimal());

                var page = System.Net.WebUtility.HtmlDecode(await resident.GetStringAsync("/Bills/Mine"));
                Assert.Contains("NT$ 1,820.50", page);
                Assert.Contains("2027-01 水費", page);
                Assert.Contains("aria-label=\"未繳 2 筆\"", page);
            }

            var other = NewClient(withApiHeader: false);
            await Login(other, "bil_api_b", withHeader: true);
            var otherMine = (await ReadJson(await other.GetAsync("/api/bills/mine"))).GetProperty("data");
            Assert.Equal(1, otherMine.GetProperty("unpaidCount").GetInt32());
            var otherPage = System.Net.WebUtility.HtmlDecode(await other.GetStringAsync("/Bills/Mine"));
            Assert.DoesNotContain("2027-01 水費", otherPage);
            Assert.Contains("aria-label=\"未繳 1 筆\"", otherPage);
        }

        [Fact]
        public async Task 過了繳費期限仍未繳_頁面與API都標示逾期()
        {
            var manager = NewClient();
            await Login(manager, "bil_api_manager");
            var overdue = await manager.PostAsJsonAsync("/api/admin/bills", Single(_householdA, 1500m, period: "2026-10", dueDate: "2026-11-15"));
            Assert.Equal(HttpStatusCode.OK, overdue.StatusCode);
            var overdueData = (await ReadJson(overdue)).GetProperty("data");
            Assert.True(overdueData.GetProperty("isOverdue").GetBoolean());
            Assert.Equal("逾期", overdueData.GetProperty("statusText").GetString());
            await manager.PostAsJsonAsync("/api/admin/bills", Single(_householdA, 1500m, period: "2099-01", dueDate: "2099-01-15"));

            var resident = NewClient(withApiHeader: false);
            await Login(resident, "bil_api_a1", withHeader: true);
            var mine = (await ReadJson(await resident.GetAsync("/api/bills/mine"))).GetProperty("data");
            Assert.Equal(1, mine.GetProperty("overdueCount").GetInt32());
            var flags = mine.GetProperty("bills").GetProperty("items").EnumerateArray().ToDictionary(b => b.GetProperty("period").GetString()!, b => b.GetProperty("isOverdue").GetBoolean());
            Assert.True(flags["2026-10"]);
            Assert.False(flags["2099-01"]);

            var page = System.Net.WebUtility.HtmlDecode(await resident.GetStringAsync("/Bills/Mine"));
            Assert.Contains("bill-card is-overdue", page);
            Assert.Contains("（已逾期）", page);
            Assert.Contains("有 1 筆帳單已經超過繳費期限", System.Text.RegularExpressions.Regex.Replace(page, "<[^>]+>", ""));

            var list = (await ReadJson(await manager.GetAsync("/api/admin/bills?Status=overdue"))).GetProperty("data");
            Assert.Equal("2026-10", Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("period").GetString());
            var managePage = System.Net.WebUtility.HtmlDecode(await NewManagerPage("/Bills/Manage?Status=overdue"));
            Assert.Contains("bill-row-overdue", managePage);
        }

        [Fact]
        public async Task 違反規則時_API回400與中文訊息()
        {
            var manager = NewClient();
            await Login(manager, "bil_api_manager");

            async Task<string?> Error(HttpResponseMessage response)
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                return (await ReadJson(response)).GetProperty("message").GetString();
            }

            Assert.Equal("請填寫帳期，例如「2027-01」。", await Error(await manager.PostAsync("/api/admin/bills/management-fees", JsonContent.Create<object?>(null))));
            Assert.Equal("金額必須大於 0。", await Error(await manager.PostAsJsonAsync("/api/admin/bills/management-fees", Batch("2027-01", 0m))));
            Assert.Equal("金額最多到小數點後兩位。", await Error(await manager.PostAsJsonAsync("/api/admin/bills", Single(_householdA, 100.123m))));
            Assert.Equal("請選擇帳單的戶別。", await Error(await manager.PostAsync("/api/admin/bills", JsonContent.Create<object?>(null))));
            Assert.Equal("找不到這筆帳單，請重新整理頁面。", await Error(await manager.PostAsJsonAsync("/api/admin/bills/999999/pay", new { paymentMethod = 1 })));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Bills"));

            var id = (await ReadJson(await manager.PostAsJsonAsync("/api/admin/bills", Single(_householdA, 1500m)))).GetProperty("data").GetProperty("id").GetInt32();
            var paid = await manager.PostAsJsonAsync($"/api/admin/bills/{id}/pay", new { paymentMethod = 2, paidDate = (string?)null });
            Assert.Equal("已將 A 棟 5F-2 2027-01 的管理費標記為已繳。", (await ReadJson(paid)).GetProperty("message").GetString());
            Assert.Equal("這筆帳單已經繳過了。", await Error(await manager.PostAsJsonAsync($"/api/admin/bills/{id}/pay", new { paymentMethod = 1 })));
            Assert.Equal("已繳的帳單不能刪除。", await Error(await manager.DeleteAsync($"/api/admin/bills/{id}")));
        }

        [Fact]
        public async Task 刪除未繳帳單_成功_缺少X_Requested_With標頭的寫入被拒絕()
        {
            var manager = NewClient();
            await Login(manager, "bil_api_manager");
            var id = (await ReadJson(await manager.PostAsJsonAsync("/api/admin/bills", Single(_householdA, 1500m)))).GetProperty("data").GetProperty("id").GetInt32();

            var noHeader = NewClient(withApiHeader: false);
            await Login(noHeader, "bil_api_manager", withHeader: true);
            Assert.Equal(HttpStatusCode.BadRequest, (await noHeader.DeleteAsync($"/api/admin/bills/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await noHeader.PostAsJsonAsync("/api/admin/bills/management-fees", Batch("2027-02", 1500m))).StatusCode);
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM Bills"));

            var deleted = await manager.DeleteAsync($"/api/admin/bills/{id}");
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            Assert.Equal("已刪除帳單。", (await ReadJson(deleted)).GetProperty("message").GetString());
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Bills"));
        }

        [Fact]
        public async Task 帳單管理頁_管理員可開且有預設帳期_住戶被導回預約頁_我的帳單所有登入者可開()
        {
            var html = System.Net.WebUtility.HtmlDecode(await NewManagerPage("/Bills/Manage?Period=2027-01&Status=unpaid"));
            Assert.Contains("帳單管理", html);
            Assert.Matches("id=\"batchPeriod\" class=\"form-control\" type=\"month\" value=\"\\d{4}-\\d{2}\"", html);
            Assert.Contains("/api/admin/bills/export?Period=2027-01&Status=unpaid", html);

            var resident = NewClient(withApiHeader: false);
            await Login(resident, "bil_api_a1", withHeader: true);
            var denied = await resident.GetAsync("/Bills/Manage");
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal("/Equipment/Reservation", new Uri(new Uri("http://localhost"), denied.Headers.Location!).AbsolutePath);
            Assert.Equal(HttpStatusCode.OK, (await resident.GetAsync("/Bills/Mine")).StatusCode);

            var anonymous = NewClient(withApiHeader: false);
            var login = await anonymous.GetAsync("/Bills/Mine");
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Contains("/Account/Login", login.Headers.Location!.OriginalString);
        }

        [Fact]
        public async Task 匯出CSV_管理員可下載_內容是UTF8與中文標題()
        {
            var manager = NewClient();
            await Login(manager, "bil_api_manager");
            await manager.PostAsJsonAsync("/api/admin/bills/management-fees", Batch("2027-01", 1500m));

            var response = await manager.GetAsync("/api/admin/bills/export?Period=2027-01");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
            Assert.StartsWith("bills-", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.Contains("編號,戶別,帳期,類型,金額", text);
            Assert.Contains("\"A 棟 5F-2\",\"2027-01\",\"管理費\",\"1500\"", text);
        }

        private async Task<string> NewManagerPage(string path)
        {
            var manager = NewClient(withApiHeader: false);
            await Login(manager, "bil_api_manager", withHeader: true);
            var response = await manager.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        private static object Batch(string period, decimal amount) => new { period, amount, dueDate = "2027-01-15" };

        private static object Single(int householdId, decimal amount, int billType = 1, string period = "2027-01", string dueDate = "2027-01-15") =>
            new { householdId, period, billType, amount, dueDate };

        private HttpClient NewClient(bool withApiHeader = true)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            client.DefaultRequestHeaders.Add("CF-Connecting-IP", "10.0.4." + Interlocked.Increment(ref _clientCounter));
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
