using SmartCommunity.Web.Models;

namespace SmartCommunity.Web.Services
{
    // 側邊欄項目旁的數字徽章（第 4 階段）：「我的快遞」顯示待領取件數、「我的帳單」顯示未繳筆數。
    //
    // 為什麼集中在這裡：共用側邊欄（_PortalSidebar.cshtml）只依賴這一個服務，不用每加一個模組就多一個 @inject；
    // 首頁的待領取提醒（ParcelReminderViewComponent）也用同一份結果。
    // 這個服務是 Scoped（每個請求一個），同一個請求裡每種徽章只查一次資料庫。
    //
    // 之後要讓其他項目顯示數字：在 GetBadge 的 switch 加一個 case，並在 PortalNavigation 用同一個 Key。
    public class PortalBadgeService
    {
        private readonly ParcelService _parcelService;
        private readonly BillService _billService;
        private readonly CurrentUserService _currentUserService;
        private readonly Dictionary<string, PortalBadge?> _cache = new();

        public PortalBadgeService(ParcelService parcelService, BillService billService, CurrentUserService currentUserService)
        {
            _parcelService = parcelService;
            _billService = billService;
            _currentUserService = currentUserService;
        }

        // 回傳某個側邊欄項目的徽章；沒有要顯示的數字（0 或這個項目沒有徽章）時回傳 null。
        public PortalBadge? GetBadge(string navKey)
        {
            if (_cache.TryGetValue(navKey, out var cached))
            {
                return cached;
            }

            var user = _currentUserService.GetCurrentUser();
            PortalBadge? badge = null;
            if (user.IsAuthenticated)
            {
                badge = navKey switch
                {
                    PortalNavigation.MyParcelsKey => Create(_parcelService.GetPendingCount(user), "待領取 {0} 件"),
                    PortalNavigation.MyBillsKey => Create(_billService.GetUnpaidCount(user), "未繳 {0} 筆"),
                    _ => null
                };
            }

            _cache[navKey] = badge;
            return badge;
        }

        private static PortalBadge? Create(int count, string labelFormat) =>
            count > 0 ? new PortalBadge(count, string.Format(labelFormat, count)) : null;
    }

    // Label 給螢幕閱讀器（aria-label），例如「待領取 2 件」。
    public sealed record PortalBadge(int Count, string Label);
}
