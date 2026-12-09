using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Core.Infrastructure;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Web.Services
{
    // CsrfProtection：防止「跨站請求偽造」（CSRF）。
    //
    // 什麼是 CSRF：使用者登入本站後去逛別的網站，那個網站偷偷對本站送出請求（例如取消預約），
    // 瀏覽器會自動帶上本站的登入 Cookie，伺服器就以為是使用者本人操作。
    //
    // 這裡用兩種做法，依端點類型分開：
    // 1. 一般頁面與頁面用的 AJAX（MVC Controller）：ASP.NET Core 內建的防偽 token。
    //    - 表單：<form method="post"> 會由 Tag Helper 自動加上隱藏欄位。
    //    - AJAX：頁面用 <partial name="_CsrfSetup" /> 放 token，wwwroot/js/csrf.js 讓 jQuery 自動帶在標頭裡。
    //    - 所有 POST / PUT / DELETE 都會自動驗證（AutoValidateAntiforgeryToken），GET 不驗。
    // 2. /api（[ApiController]，給 Swagger 與外部程式用）：要求自訂標頭 X-Requested-With。
    //    其他網站的頁面沒辦法在跨站請求加上自訂標頭（瀏覽器要先問過本站的 CORS 設定，而本站沒有開放），
    //    所以有這個標頭就代表請求是從本站頁面、Swagger 或非瀏覽器程式送出的。Swagger UI 會自動加上（見 Program.cs）。
    //
    // 之後若要擴充：新增的 MVC Controller 與 [ApiController] 都會自動套用，不需要另外標註。
    public static class CsrfProtection
    {
        public const string HeaderName = "RequestVerificationToken";
        public const string ApiHeaderName = "X-Requested-With";
        public const string ExpiredMessage = "頁面已過期或驗證失敗，請重新整理頁面後再試一次。";

        public static IServiceCollection AddAppCsrfProtection(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
        {
            services.AddAntiforgery(options =>
            {
                options.HeaderName = HeaderName;
                options.Cookie.Name = ".SmartCommunity.Csrf";
                options.Cookie.HttpOnly = true;
                // 和登入 Cookie 同一套規則：正式環境強制 HTTPS，開發或本機 http 測試可關閉。
                options.Cookie.SecurePolicy = environment.IsDevelopment() || !configuration.GetValue("Authentication:CookieSecure", true)
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always;
            });

            services.Configure<MvcOptions>(options =>
            {
                options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());   // MVC 的 POST / PUT / DELETE 一律驗證防偽 token
                options.Filters.Add(new FriendlyAntiforgeryFailureFilter());        // 驗證失敗時回中文訊息，而不是空白的 400
                options.Conventions.Add(new ApiCsrfConvention());                   // [ApiController] 改用自訂標頭檢查
            });

            return services;
        }

        // 把 [ApiController] 的防偽驗證換成「必須帶 X-Requested-With 標頭」。
        private sealed class ApiCsrfConvention : IControllerModelConvention
        {
            public void Apply(ControllerModel controller)
            {
                if (controller.Attributes.OfType<ApiControllerAttribute>().Any())
                {
                    controller.Filters.Add(new RequireApiCsrfHeaderAttribute());
                }
            }
        }
    }

    // 實作 IAntiforgeryPolicy：放在 Controller 層級時，會取代全域的 AutoValidateAntiforgeryToken。
    // 框架以「排序後最後一個」IAntiforgeryPolicy 為準：Order 要和全域的 AutoValidateAntiforgeryToken（1000）相同，
    // 才會再依範圍排序（Controller 在全域之後）而生效；用預設的 0 會排在前面，全域的防偽驗證仍然會執行。
    public sealed class RequireApiCsrfHeaderAttribute : Attribute, IAuthorizationFilter, IAntiforgeryPolicy, IOrderedFilter
    {
        public int Order => 1000;

        public void OnAuthorization(AuthorizationFilterContext context)
        {
            var method = context.HttpContext.Request.Method;
            if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method))
            {
                return;   // 讀取類請求不會改資料，不檢查
            }

            if (string.IsNullOrWhiteSpace(context.HttpContext.Request.Headers[CsrfProtection.ApiHeaderName]))
            {
                context.Result = new BadRequestObjectResult(ApiResponseFactory.OperationFailure(
                    "請求缺少 X-Requested-With 標頭（CSRF 防護），請在請求中加上 X-Requested-With: XMLHttpRequest。"));
            }
        }
    }

    // 防偽 token 驗證失敗時（例如頁面開太久、登入狀態改變），給使用者看得懂的訊息。
    // AJAX 回統一 JSON；一般表單回到原頁面並顯示錯誤（沒有來源頁時回首頁）。
    internal sealed class FriendlyAntiforgeryFailureFilter : IAlwaysRunResultFilter
    {
        public void OnResultExecuting(ResultExecutingContext context)
        {
            if (context.Result is not IAntiforgeryValidationFailedResult)
            {
                return;
            }

            if (GlobalExceptionHandler.IsApiRequest(context.HttpContext.Request))
            {
                context.Result = new BadRequestObjectResult(ApiResponseFactory.OperationFailure(CsrfProtection.ExpiredMessage));
                return;
            }

            if (context.Controller is Controller controller)
            {
                controller.TempData["Error"] = CsrfProtection.ExpiredMessage;
            }

            context.Result = new RedirectResult(SameSiteReferer(context.HttpContext.Request) ?? "/");
        }

        public void OnResultExecuted(ResultExecutedContext context)
        {
        }

        // 只接受本站的來源頁，避免被利用成任意轉址。
        private static string? SameSiteReferer(HttpRequest request)
        {
            if (Uri.TryCreate(request.Headers.Referer.ToString(), UriKind.Absolute, out var referer)
                && string.Equals(referer.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase))
            {
                // 路徑若是「//evil.com」或「/\evil.com」，瀏覽器會當成其他網站的網址，所以只接受單一斜線開頭的本站路徑。
                var path = referer.PathAndQuery;
                if (path.StartsWith('/') && !path.StartsWith("//") && !path.StartsWith("/\\"))
                {
                    return path;
                }
            }

            return null;
        }
    }
}
