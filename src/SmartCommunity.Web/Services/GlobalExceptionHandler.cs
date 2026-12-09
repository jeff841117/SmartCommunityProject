using Microsoft.AspNetCore.Diagnostics;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Web.Services
{
    // GlobalExceptionHandler：所有沒被 action 自己接住的例外，最後都會到這裡。
    //
    // 規則：
    // - API 或前端 AJAX 請求：回傳和其他 API 一樣格式的 JSON（success=false + 中文訊息），不回 HTML 錯誤頁。
    //   - BusinessRuleException：使用者可以修正的錯誤，回 400，訊息原文顯示。
    //   - 其他例外：系統錯誤，回 500 + 通用訊息；完整例外只寫進 log，不回給使用者。
    // - 一般頁面請求：不處理（回傳 false），交給 UseExceptionHandler 設定的 /Home/Error 中文錯誤頁。
    //
    // 好處：action 不用每個都寫 try/catch 才能避免外洩，新寫的 API 自動有一致的錯誤格式。
    // 之後若要擴充（例如 404 找不到資源），在 MapStatusCode 加上對應的例外型別即可。
    public sealed class GlobalExceptionHandler : IExceptionHandler
    {
        private const string GenericMessage = "系統發生錯誤，請稍後再試或聯繫管理員。";
        private readonly ILogger<GlobalExceptionHandler> _logger;

        public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
        {
            _logger = logger;
        }

        public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            // 注意：UseExceptionHandler("/Home/Error") 會先把 Request.Path 改成 /Home/Error 才呼叫這裡，
            // 所以要從 IExceptionHandlerFeature 取「出錯當下的原始路徑」來判斷是不是 API。
            var originalPath = httpContext.Features.Get<IExceptionHandlerFeature>()?.Path;
            if (!IsApiRequest(httpContext.Request, originalPath))
            {
                return false;
            }

            var isBusinessRule = exception is BusinessRuleException;
            if (isBusinessRule)
            {
                _logger.LogInformation("API 請求違反業務規則：{Path} {Message}", httpContext.Request.Path, exception.Message);
            }
            else
            {
                _logger.LogError(exception, "API 請求發生未處理的錯誤：{Path}", httpContext.Request.Path);
            }

            httpContext.Response.StatusCode = isBusinessRule ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError;
            await httpContext.Response.WriteAsJsonAsync(
                ApiResponseFactory.OperationFailure(isBusinessRule ? exception.Message : GenericMessage),
                cancellationToken);
            return true;
        }

        // 判斷是不是「要 JSON 的請求」：/api 開頭的路徑，或前端用 fetch / AJAX 送來的請求。
        public static bool IsApiRequest(HttpRequest request, string? originalPath = null)
        {
            var path = string.IsNullOrEmpty(originalPath) ? request.Path : new PathString(originalPath);
            if (path.StartsWithSegments("/api"))
            {
                return true;
            }

            if (string.Equals(request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var accept = request.Headers.Accept.ToString();
            return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                   && !accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
        }
    }
}
