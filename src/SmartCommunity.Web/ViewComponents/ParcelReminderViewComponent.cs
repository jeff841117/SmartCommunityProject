using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Services;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Web.ViewComponents
{
    // 待領取快遞提醒（第 4 階段模組三）。放在住戶登入後的首頁（預約設備）最上方。
    // 用法：@await Component.InvokeAsync("ParcelReminder")。沒有待領取的快遞時什麼都不顯示。
    // 件數和側邊欄「我的快遞」旁的數字共用 PortalBadgeService，同一個請求只查一次。
    public class ParcelReminderViewComponent : ViewComponent
    {
        private readonly PortalBadgeService _portalBadges;

        public ParcelReminderViewComponent(PortalBadgeService portalBadges)
        {
            _portalBadges = portalBadges;
        }

        public IViewComponentResult Invoke()
        {
            var badge = _portalBadges.GetBadge(PortalNavigation.MyParcelsKey);
            return badge is null ? Content(string.Empty) : View(badge.Count);
        }
    }
}
