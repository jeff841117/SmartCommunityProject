using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers
{
    // 社區公告的頁面（第 4 階段模組二）。
    // - Index：社區公告（所有登入者），只列出自己看得到的公告。
    // - Manage：公告管理（只有管理員）。新增、編輯、下架由頁面上的 JavaScript 呼叫 AdminAnnouncementsApiController。
    public class AnnouncementsController : AppControllerBase
    {
        private readonly AnnouncementService _announcementService;

        public AnnouncementsController(AnnouncementService announcementService, CurrentUserService currentUserService)
            : base(currentUserService)
        {
            _announcementService = announcementService;
        }

        [Authorize]
        public IActionResult Index([FromQuery] int page = 1)
        {
            var currentUser = GetCurrentUserInfo();
            return View(new AnnouncementBoardPageViewModel
            {
                Announcements = _announcementService.GetVisibleAnnouncements(currentUser, page),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            });
        }

        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult Manage([FromQuery] AnnouncementFilter filter)
        {
            return View(new AnnouncementManagementPageViewModel
            {
                Filter = filter,
                QueryResult = _announcementService.GetAnnouncements(filter),
                TargetBuildings = _announcementService.GetTargetBuildings(),
                CurrentUserName = GetCurrentUserInfo().UserName
            });
        }
    }
}
