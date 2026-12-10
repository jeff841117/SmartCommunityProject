using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers.Api
{
    // 快遞代收 API（第 4 階段模組三）。和公告一樣分成兩個 Controller，Swagger 上一眼看得出用途：
    // - ParcelsApiController（api/parcels）：所有登入者，只看得到「自己這一戶」的快遞。
    // - AdminParcelsApiController（api/admin/parcels）：只有管理員，快遞管理頁的按鈕都呼叫這組。
    // 業務規則與中文訊息都在 ParcelService；違反規則時丟 BusinessRuleException，由 GlobalExceptionHandler 回 400。
    [ApiController]
    [Route("api/parcels")]
    [Authorize]
    public class ParcelsApiController : ControllerBase
    {
        private readonly ParcelService _parcelService;
        private readonly CurrentUserService _currentUserService;

        public ParcelsApiController(ParcelService parcelService, CurrentUserService currentUserService)
        {
            _parcelService = parcelService;
            _currentUserService = currentUserService;
        }

        // 我這一戶的快遞：待領取在前，其餘依收件時間新到舊。沒有加入住戶時 hasHousehold = false。
        [HttpGet("mine")]
        public IActionResult GetMyParcels([FromQuery] int page = 1, [FromQuery] int pageSize = 10)
        {
            return Ok(ApiResponseFactory.DataSuccess(_parcelService.GetMyParcels(_currentUserService.GetCurrentUser(), page, pageSize)));
        }

        // 我這一戶待領取的件數（側邊欄、首頁提醒用）。
        [HttpGet("mine/pending-count")]
        public IActionResult GetMyPendingCount()
        {
            return Ok(ApiResponseFactory.DataSuccess(_parcelService.GetPendingCount(_currentUserService.GetCurrentUser())));
        }
    }

    [ApiController]
    [Route("api/admin/parcels")]
    [Authorize(Policy = AppAuthentication.ManagerPolicy)]
    public class AdminParcelsApiController : ControllerBase
    {
        private readonly ParcelService _parcelService;
        private readonly CurrentUserService _currentUserService;
        private readonly TaiwanClock _clock;

        public AdminParcelsApiController(ParcelService parcelService, CurrentUserService currentUserService, TaiwanClock clock)
        {
            _parcelService = parcelService;
            _currentUserService = currentUserService;
            _clock = clock;
        }

        // 依戶別、狀態（1 待領取、2 已領取、3 已退回）、收件日期、關鍵字篩選。
        [HttpGet]
        public IActionResult GetParcels([FromQuery] ParcelFilter filter)
        {
            return Ok(ApiResponseFactory.DataSuccess(_parcelService.GetParcels(filter)));
        }

        [HttpGet("{parcelId:int}")]
        public IActionResult GetParcel(int parcelId)
        {
            return Ok(ApiResponseFactory.DataSuccess(_parcelService.GetParcel(parcelId)));
        }

        // 登記代收時可以選的戶別（啟用中的戶）。
        [HttpGet("households")]
        public IActionResult GetHouseholdOptions()
        {
            return Ok(ApiResponseFactory.DataSuccess(_parcelService.GetHouseholdOptions()));
        }

        // 匯出 CSV：篩選條件和列表相同（不分頁，最多 5000 筆）。管理頁的「匯出 CSV」按鈕直接連到這裡。
        [HttpGet("export")]
        public IActionResult ExportParcels([FromQuery] ParcelFilter filter)
        {
            var fileBytes = _parcelService.ExportCsv(filter);
            return File(fileBytes, "text/csv; charset=utf-8", $"parcels-{_clock.Now:yyyyMMdd-HHmmss}.csv");
        }

        [HttpPost]
        public IActionResult RegisterParcel([FromBody] ParcelInput input)
        {
            var created = _parcelService.RegisterParcel(input, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(created, $"已登記 {created.HouseholdLabel} 的快遞。"));
        }

        [HttpPost("{parcelId:int}/pickup")]
        public IActionResult MarkPickedUp(int parcelId, [FromBody] ParcelPickupInput input)
        {
            var updated = _parcelService.MarkPickedUp(parcelId, input, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(updated, $"已將 {updated.HouseholdLabel} 的快遞標記為已領取。"));
        }

        [HttpPost("{parcelId:int}/return")]
        public IActionResult MarkReturned(int parcelId, [FromBody] ParcelReturnInput input)
        {
            var updated = _parcelService.MarkReturned(parcelId, input, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(updated, $"已將 {updated.HouseholdLabel} 的快遞標記為已退回。"));
        }
    }
}
