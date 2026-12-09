using SmartCommunity.SharedKernel.Audit;
using SmartCommunity.SharedKernel.Households;

namespace SmartCommunity.Identity.Households
{
    // 住戶管理用的資料模型（第 4 階段模組一）。
    // 資料表欄位見 Database/Migrations/0006_AddHouseholds.sql。

    // 住戶管理列表的一列：戶別本身 + 成員數 + 戶長帳號。
    public class HouseholdListItem
    {
        public int Id { get; set; }
        public string Building { get; set; } = string.Empty;
        public string Floor { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public int MemberCount { get; set; }
        public string? HeadUserName { get; set; }
        public DateTime CreatedAt { get; set; }

        public string Label => HouseholdLabel.Format(Building, Floor, Unit);
    }

    // 戶內成員。電子郵箱與手機只有管理員看得到（我的住戶頁不回傳，見 HouseholdService.GetMyHousehold）。
    public class HouseholdMember
    {
        public int UserId { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public bool IsHouseholdHead { get; set; }
        public bool IsActive { get; set; }
    }

    // 住戶管理頁的篩選條件。
    public class HouseholdFilter
    {
        public string? Building { get; set; }                   // 棟別（完全相符）
        public string? Keyword { get; set; }                    // 樓層、門牌或成員帳號（部分相符）
        public string? Status { get; set; }                     // active / inactive；空白代表全部
        public string? Occupancy { get; set; }                  // occupied（有成員）/ empty（沒有成員）；空白代表全部
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
    }

    public class HouseholdQueryResult
    {
        public List<HouseholdListItem> Items { get; set; } = new();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }

        public int TotalPages => PageSize <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(TotalCount / (double)PageSize));
        public bool HasPreviousPage => Page > 1;
        public bool HasNextPage => Page < TotalPages;
    }

    // 新增 / 編輯戶別的輸入。驗證在 HouseholdService（頁面與 API 共用同一套規則與中文訊息）。
    public class HouseholdInput
    {
        public string? Building { get; set; }
        public string? Floor { get; set; }
        public string? Unit { get; set; }
    }

    // 加入成員：用帳號名稱指定（管理員在畫面上輸入或從清單選）。
    public class AddHouseholdMemberInput
    {
        public string? UserName { get; set; }
    }

    // 指定戶長。
    public class SetHouseholdHeadInput
    {
        public int UserId { get; set; }
    }

    // 戶別詳細資料：管理員的「管理成員」視窗用。
    public class HouseholdDetail
    {
        public int Id { get; set; }
        public string Building { get; set; } = string.Empty;
        public string Floor { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public string Label => HouseholdLabel.Format(Building, Floor, Unit);
        public List<HouseholdMember> Members { get; set; } = new();
    }

    // 「我的住戶」：會員看自己的戶別。
    // 只有戶長看得到同戶成員名單，而且只有帳號名稱與身分（不含聯絡方式）。
    public class MyHouseholdView
    {
        public bool HasHousehold { get; set; }
        public int? HouseholdId { get; set; }
        public string? Label { get; set; }
        public bool IsHouseholdHead { get; set; }
        public bool CanSeeMembers { get; set; }
        public List<MyHouseholdMember> Members { get; set; } = new();
    }

    public class MyHouseholdMember
    {
        public string UserName { get; set; } = string.Empty;
        public bool IsHouseholdHead { get; set; }
    }

    // 尚未綁定戶別的帳號（加入成員時的候選清單）。
    public class UnassignedAccount
    {
        public int UserId { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
    }

    // 住戶模組的操作紀錄編號（100～199，見 AdminActionCatalog）與中文名稱。
    // RegisterNames 由 AddIdentityModule 與 HouseholdService 的靜態建構子呼叫：
    // 網站啟動時就登記（操作紀錄頁的篩選選單才有這些項目），單獨使用 HouseholdService（例如測試）時也一定已登記。
    public static class HouseholdAuditCodes
    {
        public const int CreateHousehold = 100;
        public const int UpdateHousehold = 101;
        public const int DeactivateHousehold = 102;
        public const int ActivateHousehold = 103;
        public const int AddMember = 110;
        public const int RemoveMember = 111;
        public const int SetHead = 112;

        public const int TargetHousehold = 100;

        public static void RegisterNames()
        {
            AdminActionCatalog.RegisterAction(CreateHousehold, "新增戶別");
            AdminActionCatalog.RegisterAction(UpdateHousehold, "修改戶別");
            AdminActionCatalog.RegisterAction(DeactivateHousehold, "停用戶別");
            AdminActionCatalog.RegisterAction(ActivateHousehold, "啟用戶別");
            AdminActionCatalog.RegisterAction(AddMember, "加入住戶成員");
            AdminActionCatalog.RegisterAction(RemoveMember, "移出住戶成員");
            AdminActionCatalog.RegisterAction(SetHead, "指定戶長");
            AdminActionCatalog.RegisterTarget(TargetHousehold, "戶別");
        }
    }
}
