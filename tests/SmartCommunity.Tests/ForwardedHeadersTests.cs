using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using System.Net;

namespace SmartCommunity.Tests
{
    // 正式站架構：瀏覽器 --https--> Cloudflare --> cloudflared --http--> 本機網站。
    // 網站本身收到的是 http，但 cloudflared 會帶 X-Forwarded-Proto: https 告訴網站「使用者其實是走 https」。
    //
    // 這組測試用「正式環境設定」（Cookie 一律 Secure）啟動網站，模擬 cloudflared 轉進來的請求，
    // 確認網站有讀這個標頭；否則防偽系統看到「Cookie 要 Secure 但請求是 http」會直接丟例外，
    // 登入頁、首頁等有表單的頁面全部變成 500。
    [Collection("Database")]
    public class ForwardedHeadersTests : IClassFixture<ForwardedHeadersTests.ProductionLikeFactory>
    {
        private readonly ProductionLikeFactory _factory;

        public ForwardedHeadersTests(ProductionLikeFactory factory)
        {
            _factory = factory;
        }

        [Theory]
        [InlineData("/Account/Login")]
        [InlineData("/")]
        public async Task 經由cloudflared轉入的https請求_有表單的頁面正常開啟且Cookie帶Secure(string path)
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Forwarded-Proto", "https");

            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // 頁面產生表單時會發防偽 Cookie，正式環境必須帶 Secure。
            Assert.True(response.Headers.TryGetValues("Set-Cookie", out var cookies));
            var csrfCookie = Assert.Single(cookies, c => c.StartsWith(".SmartCommunity.Csrf=", StringComparison.Ordinal));
            Assert.Contains("secure", csrfCookie, StringComparison.OrdinalIgnoreCase);
        }

        // 使用者用 http:// 進站時，Cloudflare 會帶 X-Forwarded-Proto: http（沒經過 cloudflared 直接打本機埠則沒有標頭）。
        // 這兩種情況都要轉到 https，而不是讓防偽系統丟例外變成 500。
        [Theory]
        [InlineData("http")]
        [InlineData(null)]
        public async Task 用http進站_會被轉到https而不是500(string? forwardedProto)
        {
            using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            using var request = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
            if (forwardedProto != null)
            {
                request.Headers.Add("X-Forwarded-Proto", forwardedProto);
            }

            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
            Assert.Equal("https://localhost/Account/Login", response.Headers.Location?.ToString());
        }

        // 用「Production」環境啟動，且不關閉 Secure Cookie（和正式站一樣）。
        public sealed class ProductionLikeFactory : WebApplicationFactory<Program>
        {
            protected override void ConfigureWebHost(IWebHostBuilder builder)
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:Default", TestDatabase.ConnectionString);
                builder.UseSetting("PasswordResetEmail:EnablePythonBridge", "false");
            }
        }
    }
}
