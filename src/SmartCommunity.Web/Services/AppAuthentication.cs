using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;
using SmartCommunity.Web.Models;
using System.Security.Claims;

namespace SmartCommunity.Web.Services
{
    // AppAuthentication：登入狀態改用 ASP.NET Core 的 Cookie 認證，取代原本手動寫 Session。
    //
    // 為什麼要換：
    // - 原本登入後把 UserId / 角色寫進 Session，Session ID 在登入前後是同一個（Session 固定攻擊的風險），
    //   權限也只能在每個 action 裡自己 if 判斷，漏寫一個就是漏洞。
    // - Cookie 認證在登入時一定簽發一張新的加密票證（用 DataProtection 金鑰加密，竄改就失效），
    //   權限可以用 [Authorize] / [Authorize(Policy = AppAuthentication.ManagerPolicy)] 宣告，由框架統一擋下。
    //
    // 伺服器端撤銷（登出、停用、改密碼後舊 Cookie 立刻失效）：
    // Cookie 不像 Session 存在伺服器，被複製走的 Cookie 原本可以一直用到過期。所以每次請求都會比對資料庫：
    // 帳號仍啟用、角色沒變、「登入版本號」（member.authVersion）和 Cookie 裡的一致，才算有效。
    // 版本號在登出、停用 / 啟用、改密碼時 +1。查詢結果快取 30 秒減少資料庫負擔，帳號狀態改變時會立刻清掉快取。
    //
    // 之後若要擴充：新增角色或權限時，在 AddAppAuthentication 裡加一個 Policy，再到 Controller 標上對應的 Policy 名稱。
    public static class AppAuthentication
    {
        public const string ManagerPolicy = "Manager";
        private const string CookieName = ".SmartCommunity.Auth";
        private const string AuthVersionClaim = "auth_version";
        private static readonly TimeSpan AuthStateCacheDuration = TimeSpan.FromSeconds(30);

        public static IServiceCollection AddAppAuthentication(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
        {
            services
                .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(options =>
                {
                    options.Cookie.Name = CookieName;
                    options.Cookie.HttpOnly = true;                     // 前端 JavaScript 讀不到，降低 XSS 偷走登入狀態的風險
                    options.Cookie.SameSite = SameSiteMode.Lax;         // 其他網站發起的 POST 不會帶上這張 Cookie
                    options.Cookie.IsEssential = true;
                    // 正式站由 Cloudflare 提供 HTTPS，瀏覽器端一定是 https，所以 Cookie 一律加上 Secure。
                    // 開發環境（http://localhost）用 SameAsRequest；本機以正式模式做 http 測試時可用設定 Authentication:CookieSecure=false。
                    options.Cookie.SecurePolicy = environment.IsDevelopment() || !configuration.GetValue("Authentication:CookieSecure", true)
                        ? CookieSecurePolicy.SameAsRequest
                        : CookieSecurePolicy.Always;
                    options.ExpireTimeSpan = TimeSpan.FromMinutes(30);  // 和原本 Session 的 30 分鐘閒置過期一致
                    options.SlidingExpiration = true;                   // 有操作就自動延長
                    options.LoginPath = "/Account/Login";
                    options.AccessDeniedPath = "/Equipment/Reservation";

                    // API 與前端 AJAX 不要被轉址到登入頁（會拿到一整頁 HTML），改回 401 / 403 + 統一 JSON。
                    options.Events.OnRedirectToLogin = context => WriteApiOrRedirect(context, StatusCodes.Status401Unauthorized, "請先登入。");
                    options.Events.OnRedirectToAccessDenied = context => WriteApiOrRedirect(context, StatusCodes.Status403Forbidden, "您沒有管理員權限。");
                    // 每個帶著登入 Cookie 的請求都檢查一次帳號目前狀態，不符合就當成沒登入。
                    options.Events.OnValidatePrincipal = ValidatePrincipalAsync;
                });

            services.AddAuthorization(options =>
            {
                // 管理者：角色是 manager 或 admin（和 AccountDisplayHelper.IsManagerRole 同一套規則）。
                options.AddPolicy(ManagerPolicy, policy => policy
                    .RequireAuthenticatedUser()
                    .RequireAssertion(context => AccountDisplayHelper.IsManagerRole(context.User.FindFirstValue(ClaimTypes.Role))));
            });

            return services;
        }

        // 登入成功後呼叫：簽發新的認證 Cookie，並記下目前的登入版本號。
        public static Task SignInAsync(HttpContext httpContext, account user)
        {
            // 直接查資料庫（不走快取）：登入驗證時可能剛把舊明碼升級成雜湊，版本號已經變了。
            var state = httpContext.RequestServices.GetRequiredService<AccountRepository>().GetAuthState(user.id)
                ?? throw new InvalidOperationException("登入的帳號不存在。");
            var cache = httpContext.RequestServices.GetRequiredService<IMemoryCache>();
            cache.Set(CacheKey(user.id), state, AuthStateCacheDuration);

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user.id.ToString()),
                new(ClaimTypes.Name, user.userName),
                new(ClaimTypes.Role, state.Role),
                new(AuthVersionClaim, state.AuthVersion.ToString())
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            return httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        }

        // 登出：版本號 +1，讓這個帳號所有已發出的 Cookie（包含被複製走的）都失效，再刪掉瀏覽器的 Cookie。
        // 注意：這代表在一台裝置登出，其他裝置也會一起登出。
        public static Task SignOutAsync(HttpContext httpContext)
        {
            if (int.TryParse(httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            {
                httpContext.RequestServices.GetRequiredService<AccountRepository>().IncrementAuthVersion(userId);
                ForgetCachedAuthState(httpContext.RequestServices.GetRequiredService<IMemoryCache>(), userId);
            }

            return httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }

        // 帳號狀態改變後呼叫，讓下一個請求重新查資料庫，不用等快取過期。
        // 快取鍵定義在帳號模組的 AuthStateCache，帳號模組改密碼、停用時也會直接用它清快取。
        public static void ForgetCachedAuthState(IMemoryCache cache, int userId) => AuthStateCache.Forget(cache, userId);

        private static string CacheKey(int userId) => AuthStateCache.Key(userId);

        private static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
        {
            var principal = context.Principal;
            var valid = false;
            if (principal != null
                && int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
                && int.TryParse(principal.FindFirstValue(AuthVersionClaim), out var cookieVersion))
            {
                var services = context.HttpContext.RequestServices;
                var cache = services.GetRequiredService<IMemoryCache>();
                var state = cache.GetOrCreate(CacheKey(userId), entry =>
                {
                    entry.AbsoluteExpirationRelativeToNow = AuthStateCacheDuration;
                    return services.GetRequiredService<AccountRepository>().GetAuthState(userId);
                });

                valid = state != null
                    && state.IsActive
                    && state.AuthVersion == cookieVersion
                    && string.Equals(state.Role, principal.FindFirstValue(ClaimTypes.Role), StringComparison.OrdinalIgnoreCase);
            }

            if (!valid)
            {
                // 拒絕這張 Cookie：本次請求視為沒登入，並請瀏覽器刪掉它。
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        }

        private static async Task WriteApiOrRedirect(RedirectContext<CookieAuthenticationOptions> context, int statusCode, string message)
        {
            if (GlobalExceptionHandler.IsApiRequest(context.Request))
            {
                context.Response.StatusCode = statusCode;
                await context.Response.WriteAsJsonAsync(ApiResponseFactory.OperationFailure(message));
                return;
            }

            context.Response.Redirect(context.RedirectUri);
        }
    }
}
