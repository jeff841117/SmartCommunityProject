using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers.Api
{
    // 社區公告 API（第 4 階段模組二）。分成兩個 Controller，讓 Swagger 上一眼看得出哪些是住戶用、哪些是管理用：
    // - AnnouncementsApiController（api/announcements）：所有登入者，只回傳自己看得到的公告（全體 + 自己這一棟）。
    // - AdminAnnouncementsApiController（api/admin/announcements）：只有管理員，公告管理頁的按鈕都呼叫這組。
    // 業務規則與中文訊息都在 AnnouncementService；違反規則時丟 BusinessRuleException，由 GlobalExceptionHandler 回 400。
    [ApiController]
    [Route("api/announcements")]
    [Authorize]
    public class AnnouncementsApiController : ControllerBase
    {
        private readonly AnnouncementService _announcementService;
        private readonly CurrentUserService _currentUserService;

        public AnnouncementsApiController(AnnouncementService announcementService, CurrentUserService currentUserService)
        {
            _announcementService = announcementService;
            _currentUserService = currentUserService;
        }

        // 我看得到的公告：置頂在前，其餘依上架時間新到舊。
        [HttpGet]
        public IActionResult GetVisibleAnnouncements([FromQuery] int page = 1, [FromQuery] int pageSize = 10)
        {
            return Ok(ApiResponseFactory.DataSuccess(_announcementService.GetVisibleAnnouncements(_currentUserService.GetCurrentUser(), page, pageSize)));
        }

        // 我看得到的緊急公告（首頁醒目提示用）。
        [HttpGet("emergencies")]
        public IActionResult GetVisibleEmergencies()
        {
            return Ok(ApiResponseFactory.DataSuccess(_announcementService.GetVisibleEmergencies(_currentUserService.GetCurrentUser())));
        }
    }

    [ApiController]
    [Route("api/admin/announcements")]
    [Authorize(Policy = AppAuthentication.ManagerPolicy)]
    public class AdminAnnouncementsApiController : ControllerBase
    {
        private readonly AnnouncementService _announcementService;
        private readonly CurrentUserService _currentUserService;

        public AdminAnnouncementsApiController(AnnouncementService announcementService, CurrentUserService currentUserService)
        {
            _announcementService = announcementService;
            _currentUserService = currentUserService;
        }

        [HttpGet]
        public IActionResult GetAnnouncements([FromQuery] AnnouncementFilter filter)
        {
            return Ok(ApiResponseFactory.DataSuccess(_announcementService.GetAnnouncements(filter)));
        }

        [HttpGet("{announcementId:int}")]
        public IActionResult GetAnnouncement(int announcementId)
        {
            return Ok(ApiResponseFactory.DataSuccess(_announcementService.GetAnnouncement(announcementId)));
        }

        // 可以選的發送棟別（目前有啟用中戶別的棟別）。
        [HttpGet("target-buildings")]
        public IActionResult GetTargetBuildings()
        {
            return Ok(ApiResponseFactory.DataSuccess(_announcementService.GetTargetBuildings()));
        }

        [HttpPost]
        public IActionResult CreateAnnouncement([FromBody] AnnouncementInput input)
        {
            var created = _announcementService.CreateAnnouncement(input, _currentUserService.GetCurrentUser());
            var message = created.Status == AnnouncementStatuses.Scheduled ? "已新增公告，會在上架時間自動顯示。" : "已發布公告。";
            return Ok(ApiResponseFactory.DataSuccess(created, message));
        }

        [HttpPut("{announcementId:int}")]
        public IActionResult UpdateAnnouncement(int announcementId, [FromBody] AnnouncementInput input)
        {
            var updated = _announcementService.UpdateAnnouncement(announcementId, input, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.DataSuccess(updated, "已更新公告。"));
        }

        [HttpPost("{announcementId:int}/withdraw")]
        public IActionResult WithdrawAnnouncement(int announcementId)
        {
            _announcementService.WithdrawAnnouncement(announcementId, _currentUserService.GetCurrentUser());
            return Ok(ApiResponseFactory.OperationSuccess("已下架公告。"));
        }
    }
}
