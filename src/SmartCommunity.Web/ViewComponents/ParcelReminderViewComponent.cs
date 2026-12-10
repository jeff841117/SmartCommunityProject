using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.ViewComponents
{
    // 待領取快遞提醒（第 4 階段模組三）。放在住戶登入後的首頁（預約設備）最上方。
    // 用法：@await Component.InvokeAsync("ParcelReminder")。沒有待領取的快遞時什麼都不顯示。
    // 側邊欄「我的快遞」旁的件數由 _PortalSidebar 自己查（見該檔）。
    public class ParcelReminderViewComponent : ViewComponent
    {
        private readonly ParcelService _parcelService;
        private readonly CurrentUserService _currentUserService;

        public ParcelReminderViewComponent(ParcelService parcelService, CurrentUserService currentUserService)
        {
            _parcelService = parcelService;
            _currentUserService = currentUserService;
        }

        public IViewComponentResult Invoke()
        {
            var pendingCount = _parcelService.GetPendingCount(_currentUserService.GetCurrentUser());
            return pendingCount == 0 ? Content(string.Empty) : View(pendingCount);
        }
    }
}
