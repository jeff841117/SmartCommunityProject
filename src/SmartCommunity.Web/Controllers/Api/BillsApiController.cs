using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers.Api
{
    // 社區帳單 API（第 4 階段模組四）。和公告、快遞一樣分成兩個 Controller：
    // - BillsApiController（api/bills）：所有登入者，只看得到「自己這一戶」的帳單與未繳總額。
    // - AdminBillsApiController（api/admin/bills）：只有管理員，帳單管理頁的按鈕都呼叫這組。
    // 業務規則與中文訊息都在 BillService；違反規則時丟 BusinessRuleException，由 GlobalExceptionHandler 回 400。
    // 不串金流：住戶端沒有繳費 API，只由管理員標記已繳。
    [ApiController]
    [Route("api/bills")]
    [Authorize]
    public class BillsApiController : ControllerBase
    {
        private readonly BillService _billService;
        private readonly CurrentUserService _currentUserService;

        public BillsApiController(BillService billService, CurrentUserService currentUserService)
        {
            _billService = billService;
            _currentUserService = currentUserService;
        }

        // 我這一戶的帳單：未繳在前。回傳未繳筆數、逾期筆數、未繳總額；每筆帳單的 isOverdue 標示是否逾期。
        [HttpGet("mine")]
        public IActionResult GetMyBills([FromQuery] int page = 1, [FromQuery] int pageSize = 12)
        {
            return Ok(ApiResponseFactory.DataSuccess(_billService.GetMyBills(_currentUserService.GetCurrentUser(), page, pageSize)));
        }
    }

    [ApiController]
    [Route("api/admin/bills")]
    [Authorize(Policy = AppAuthentication.ManagerPolicy)]
    public class AdminBillsApiController : ControllerBase
    {
        private readonly BillService _billService;
        private readonly CurrentUserService _currentUserService;
        private readonly TaiwanClock _clock;

        public AdminBillsApiController(BillService billService, CurrentUserService currentUserService, TaiwanClock clock)
        {
            _billService = billService;
            _currentUserService = currentUserService;
            _clock = clock;
        }

        // 依帳期（例如 2027-01）、類型（1 管理費、2 水費、3 電費）、狀態（unpaid / overdue / paid）、戶別篩選。
        [HttpGet]
        public IActionResult GetBills([FromQuery] BillFilter filter)
        {
            return Ok(ApiResponseFactory.DataSuccess(_billService.GetBills(filter)));
        }

        [HttpGet("{billId:int}")]
        public IActionResult GetBill(int billId)
        {
            return Ok(ApiResponseFactory.DataSuccess(_billService.GetBill(billId)));
        }

        // 新增帳單時可以選的戶別（啟用中的戶）。
        [HttpGet("households")]
        public IActionResult GetHouseholdOptions()
        {
            return Ok(ApiResponseFactory.DataSuccess(_billService.GetHouseholdOptions()));
        }

        // 匯出 CSV：篩選條件和列表相同（不分頁）。管理頁的「匯出 CSV」按鈕直接連到這裡。
        [HttpGet("export")]
        public IActionResult ExportBills([FromQuery] BillFilter filter)
        {
            var fileBytes = _billService.ExportCsv(filter);
            return File(fileBytes, "text/csv; charset=utf-8", $"bills-{_clock.Now:yyyyMMdd-HHmmss}.csv");
        }

        [HttpPost]
        public IActionResult CreateBill([FromBody] BillInput input)
        {
            var created = _billService.CreateBill(input, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(created, $"已新增 {created.HouseholdLabel} {created.Period} 的{created.BillTypeText}帳單。"));
        }

        // 批次產生某個帳期所有啟用中戶別的管理費；這一期已經有管理費的戶會略過。
        [HttpPost("management-fees")]
        public IActionResult CreateManagementFees([FromBody] BillBatchInput input)
        {
            var result = _billService.CreateManagementFees(input, _currentUserService.GetCurrentUser());
            var message = result.SkippedCount == 0
                ? $"已產生 {result.Period} 管理費，共 {result.CreatedCount} 戶。"
                : $"已產生 {result.Period} 管理費：新增 {result.CreatedCount} 戶，{result.SkippedCount} 戶已經有這一期的管理費，已略過。";
            return Ok(ApiResponseFactory.DataSuccess(result, message));
        }

        [HttpPost("{billId:int}/pay")]
        public IActionResult MarkPaid(int billId, [FromBody] BillPaymentInput input)
        {
            var updated = _billService.MarkPaid(billId, input, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(updated, $"已將 {updated.HouseholdLabel} {updated.Period} 的{updated.BillTypeText}標記為已繳。"));
        }

        // 刪除未繳的帳單（開錯時更正用）；已繳的帳單不能刪。
        [HttpDelete("{billId:int}")]
        public IActionResult DeleteBill(int billId)
        {
            _billService.DeleteBill(billId, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.OperationSuccess("已刪除帳單。"));
        }
    }
}
