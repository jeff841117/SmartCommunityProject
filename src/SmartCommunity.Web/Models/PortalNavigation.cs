namespace SmartCommunity.Web.Models
{
    // 前後台側邊欄的項目與順序：全站只在這裡定義一次（Views/Shared/_PortalSidebar.cshtml 依這裡畫出來）。
    //
    // 以前每個頁面各寫一份側邊欄，新增功能時要改好幾個檔案，容易漏改或順序不一致。
    // 第 4 階段每完成一個模組，在對應的清單照固定順序加一行即可（順序見 docs/PHASE4_NEW_MODULES_PLAN.md 2.4）。
    public static class PortalNavigation
    {
        // 會顯示數字徽章的項目（見 Services/PortalBadgeService.cs）。
        public const string MyParcelsKey = "my-parcels";
        public const string MyBillsKey = "my-bills";

        public const string BrandName = "智慧社區系統";

        // 管理功能（只有管理員看得到）。
        public static readonly IReadOnlyList<PortalNavItem> ManagerItems =
        [
            new("accounts", "帳戶管理", "/Home/Index"),
            new("households", "住戶管理", "/Households/Index"),
            new("equipment", "設備管理", "/Equipment/Index"),
            new("reservation-dashboard", "預約與排隊總覽", "/Equipment/ReservationDashboard"),
            new("announcements-manage", "公告管理", "/Announcements/Manage"),
            new("parcels-manage", "快遞管理", "/Parcels/Manage"),
            new("bills-manage", "帳單管理", "/Bills/Manage"),
            new("admin-action-logs", "管理者操作紀錄", "/Home/AdminActionLogs")
        ];

        // 會員功能（所有登入者）。
        public static readonly IReadOnlyList<PortalNavItem> MemberItems =
        [
            new("announcements", "社區公告", "/Announcements/Index"),
            new("reservation", "預約設備", "/Equipment/Reservation"),
            new("my-reservations", "我的預約", "/Equipment/MyReservations"),
            new("my-household", "我的住戶", "/Households/Mine"),
            new(MyParcelsKey, "我的快遞", "/Parcels/Mine"),
            new(MyBillsKey, "我的帳單", "/Bills/Mine")
        ];
    }

    public sealed record PortalNavItem(string Key, string Text, string Href);

    // 每個頁面傳給側邊欄的資料：目前在哪一頁（反白）、品牌下方的副標題、要不要顯示管理功能。
    public sealed record PortalSidebarModel(string ActiveKey, string Subtitle, bool ShowManagerSection);
}
