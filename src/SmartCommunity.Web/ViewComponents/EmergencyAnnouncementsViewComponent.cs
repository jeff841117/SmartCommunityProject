using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.ViewComponents
{
    // 緊急公告醒目提示（第 4 階段模組二）。放在住戶登入後的首頁（預約設備）與社區公告頁的最上方。
    // 用法：在頁面寫 @await Component.InvokeAsync("EmergencyAnnouncements")。沒有緊急公告時什麼都不顯示。
    // 之後其他頁面也要顯示時，在該頁面加同一行，並引用 css/announcements.css。
    public class EmergencyAnnouncementsViewComponent : ViewComponent
    {
        private readonly AnnouncementService _announcementService;
        private readonly CurrentUserService _currentUserService;

        public EmergencyAnnouncementsViewComponent(AnnouncementService announcementService, CurrentUserService currentUserService)
        {
            _announcementService = announcementService;
            _currentUserService = currentUserService;
        }

        public IViewComponentResult Invoke()
        {
            var emergencies = _announcementService.GetVisibleEmergencies(_currentUserService.GetCurrentUser());
            return emergencies.Count == 0 ? Content(string.Empty) : View(emergencies);
        }
    }
}
