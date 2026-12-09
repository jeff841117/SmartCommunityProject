namespace SmartCommunity.Web.Services
{
    // 集中放限流政策的名稱與「怎麼辨識同一個使用者」的規則，
    // 讓 Program.cs 註冊與 Controller 標記使用同一個常數，不會打錯字。
    public static class RateLimitPolicies
    {
        // 登入、忘記密碼等容易被暴力嘗試的端點。
        public const string Auth = "auth";

        // 取得真正的來源 IP。
        // 正式站是 cloudflared 轉進 localhost，RemoteIpAddress 永遠是 127.0.0.1，
        // 如果直接用它，所有人會共用同一個次數額度，一個人被擋就全部被擋。
        // Cloudflare 會在 CF-Connecting-IP 標頭放真實來源 IP，所以優先讀它。
        // 注意：這個標頭只有在網站「只透過 Cloudflare 對外」時才可信；
        // 之後若改成直接對外開放埠號，要改用 ForwardedHeaders 並設定可信任的 Proxy。
        public static string GetClientIp(HttpContext httpContext)
        {
            var cloudflareIp = httpContext.Request.Headers["CF-Connecting-IP"].ToString();
            if (!string.IsNullOrWhiteSpace(cloudflareIp))
            {
                return cloudflareIp;
            }

            return httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        }
    }
}
