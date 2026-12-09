using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers.Api
{
    // 住戶／房號 API（第 4 階段模組一）。住戶管理頁的按鈕也是呼叫這組 API，所以「頁面能做的，API 都能做」。
    //
    // 權限：
    // - 整個 Controller 至少要登入（[Authorize]）：沒登入回 401。
    // - 管理功能標上 Manager Policy：一般會員回 403。只有 GET me（我的住戶）開放給所有登入者。
    // 業務規則與中文訊息都在 HouseholdService；違反規則時丟 BusinessRuleException，由 GlobalExceptionHandler 回 400。
    [ApiController]
    [Route("api/households")]
    [Authorize]
    public class HouseholdsApiController : ControllerBase
    {
        private readonly HouseholdService _householdService;
        private readonly CurrentUserService _currentUserService;

        public HouseholdsApiController(HouseholdService householdService, CurrentUserService currentUserService)
        {
            _householdService = householdService;
            _currentUserService = currentUserService;
        }

        // 我的住戶：任何登入者都能查自己的戶別；戶長多看得到同戶成員。
        [HttpGet("me")]
        public IActionResult GetMyHousehold()
        {
            return Ok(ApiResponseFactory.DataSuccess(_householdService.GetMyHousehold(_currentUserService.GetCurrentUser())));
        }

        [HttpGet]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult GetHouseholds([FromQuery] HouseholdFilter filter)
        {
            return Ok(ApiResponseFactory.DataSuccess(_householdService.GetHouseholds(filter)));
        }

        [HttpGet("{householdId:int}")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult GetHousehold(int householdId)
        {
            return Ok(ApiResponseFactory.DataSuccess(_householdService.GetDetail(householdId)));
        }

        // 尚未綁定戶別的帳號（加入成員的候選清單）。
        [HttpGet("unassigned-accounts")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult GetUnassignedAccounts([FromQuery] string? keyword)
        {
            return Ok(ApiResponseFactory.DataSuccess(_householdService.GetUnassignedAccounts(keyword)));
        }

        [HttpPost]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult CreateHousehold([FromBody] HouseholdInput input)
        {
            var created = _householdService.CreateHousehold(input, CurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(created, $"已新增 {created.Label}。"));
        }

        [HttpPut("{householdId:int}")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult UpdateHousehold(int householdId, [FromBody] HouseholdInput input)
        {
            var updated = _householdService.UpdateHousehold(householdId, input, CurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(updated, $"已更新為 {updated.Label}。"));
        }

        [HttpPost("{householdId:int}/deactivate")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult DeactivateHousehold(int householdId)
        {
            _householdService.DeactivateHousehold(householdId, CurrentUser());
            return Ok(ApiResponseFactory.OperationSuccess("已停用這一戶。"));
        }

        [HttpPost("{householdId:int}/activate")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult ActivateHousehold(int householdId)
        {
            _householdService.ActivateHousehold(householdId, CurrentUser());
            return Ok(ApiResponseFactory.OperationSuccess("已啟用這一戶。"));
        }

        [HttpPost("{householdId:int}/members")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult AddMember(int householdId, [FromBody] AddHouseholdMemberInput input)
        {
            var detail = _householdService.AddMember(householdId, input, CurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(detail, "已加入成員。"));
        }

        [HttpDelete("{householdId:int}/members/{userId:int}")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult RemoveMember(int householdId, int userId)
        {
            var detail = _householdService.RemoveMember(householdId, userId, CurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(detail, "已移出成員。"));
        }

        [HttpPost("{householdId:int}/head")]
        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult SetHead(int householdId, [FromBody] SetHouseholdHeadInput input)
        {
            var detail = _householdService.SetHead(householdId, input, CurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(detail, "已更新戶長。"));
        }

        private CurrentUser CurrentUser() => _currentUserService.GetCurrentUser();
    }
}
