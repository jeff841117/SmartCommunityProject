using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;
using System.Text.Json;

namespace SmartCommunity.Tests
{
    // 例外處理的安全規則：只有我們寫給使用者的業務訊息可以原樣顯示，其他例外原文一律不外洩。
    public class ExceptionHandlingTests
    {
        private const string InternalDetail = "Invalid object name 'dbo.member_secret'. Server=prod-db";

        [Fact]
        public void 業務規則例外_訊息原樣顯示()
        {
            Assert.Equal("可使用時間需介於 1 到 1440 分鐘之間。",
                ApiExceptionTranslator.ToUserMessage(new BusinessRuleException("可使用時間需介於 1 到 1440 分鐘之間。")));
            Assert.Equal(new EquipmentBusyException().Message,
                ApiExceptionTranslator.ToUserMessage(new EquipmentBusyException()));
        }

        [Theory]
        [InlineData(typeof(InvalidOperationException))]
        [InlineData(typeof(ArgumentException))]
        [InlineData(typeof(Exception))]
        public void 框架或系統例外_即使呼叫端把原文當預設值_也不會外洩(Type exceptionType)
        {
            var exception = (Exception)Activator.CreateInstance(exceptionType, InternalDetail)!;
            var message = ApiExceptionTranslator.ToUserMessage(exception, exception.Message);
            Assert.DoesNotContain("dbo.", message);
            Assert.DoesNotContain("Server=", message);
        }

        [Fact]
        public async Task API請求_業務規則例外回400與原訊息()
        {
            var (handled, status, body) = await Handle("/api/reservations/future", new BusinessRuleException("設備不存在"));
            Assert.True(handled);
            Assert.Equal(400, status);
            Assert.False(body.GetProperty("success").GetBoolean());
            Assert.Equal("設備不存在", body.GetProperty("message").GetString());
        }

        [Fact]
        public async Task API請求_系統例外回500與通用訊息_不含原文()
        {
            var (handled, status, body) = await Handle("/api/reservations/me", new InvalidOperationException(InternalDetail));
            Assert.True(handled);
            Assert.Equal(500, status);
            var message = body.GetProperty("message").GetString()!;
            Assert.DoesNotContain("dbo.", message);
            Assert.DoesNotContain("Server=", message);
        }

        // 實際執行時，UseExceptionHandler 會先把路徑改成 /Home/Error 再呼叫處理器，
        // 處理器必須用「出錯當下的原始路徑」判斷（曾因此把 API 錯誤回成 HTML 頁面）。
        [Fact]
        public async Task 路徑已被改寫成錯誤頁時_仍依原始API路徑回JSON()
        {
            var (handled, status, body) = await Handle("/Home/Error", new BusinessRuleException("設備不存在"),
                context => context.Features.Set<IExceptionHandlerFeature>(new ExceptionHandlerFeature
                {
                    Path = "/api/reservations/planning",
                    Error = new BusinessRuleException("設備不存在")
                }));
            Assert.True(handled);
            Assert.Equal(400, status);
            Assert.Equal("設備不存在", body.GetProperty("message").GetString());
        }

        [Fact]
        public async Task 前端AJAX請求_也回JSON()
        {
            var (handled, status, _) = await Handle("/Equipment/GetQueueInfo", new Exception(InternalDetail),
                context => context.Request.Headers["X-Requested-With"] = "XMLHttpRequest");
            Assert.True(handled);
            Assert.Equal(500, status);
        }

        [Fact]
        public async Task 一般頁面請求_不處理_交給中文錯誤頁()
        {
            var (handled, _, _) = await Handle("/Equipment/Index", new Exception(InternalDetail),
                context => context.Request.Headers.Accept = "text/html,application/xhtml+xml");
            Assert.False(handled);
        }

        private static async Task<(bool Handled, int Status, JsonElement Body)> Handle(
            string path, Exception exception, Action<HttpContext>? configure = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Response.Body = new MemoryStream();
            configure?.Invoke(context);

            var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance);
            var handled = await handler.TryHandleAsync(context, exception, CancellationToken.None);

            context.Response.Body.Position = 0;
            var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
            var body = string.IsNullOrEmpty(text) ? default : JsonDocument.Parse(text).RootElement;
            return (handled, context.Response.StatusCode, body);
        }
    }
}
