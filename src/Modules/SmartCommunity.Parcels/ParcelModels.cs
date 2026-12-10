namespace SmartCommunity.Parcels
{
    // 快遞模組的資料模型（第 4 階段模組三）。資料表欄位見 Database/Migrations/0008_AddParcels.sql。

    // 快遞狀態。資料庫存數字，畫面顯示中文。
    // 狀態只能從「待領取」改成「已領取」或「已退回」，不能倒回去，也不能在已領取、已退回之間互換。
    public static class ParcelStatuses
    {
        public const int Pending = 1;
        public const int PickedUp = 2;
        public const int Returned = 3;

        public static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
        {
            [Pending] = "待領取",
            [PickedUp] = "已領取",
            [Returned] = "已退回"
        };

        public static string GetText(int status) => Names.TryGetValue(status, out var text) ? text : "未知";
    }

    // 登記代收的輸入。驗證都在 ParcelService（頁面與 API 共用同一套中文訊息）。
    public class ParcelInput
    {
        public int? HouseholdId { get; set; }
        public string? Carrier { get; set; }                    // 物流業者，例如「黑貓宅急便」
        public string? TrackingNumber { get; set; }             // 追蹤號碼（選填）
        public string? Description { get; set; }                // 品項描述，例如「紙箱一件」
        public DateTime? ReceivedAt { get; set; }               // 收件時間；空白代表現在
    }

    // 標記已領取：領取人是文字（例如「本人」「代領：王小明」），因為代領的人不一定有帳號。
    public class ParcelPickupInput
    {
        public string? PickedUpBy { get; set; }
    }

    // 標記退回：必須寫原因。
    public class ParcelReturnInput
    {
        public string? Reason { get; set; }
    }

    // 一件快遞（後台列表、我的快遞共用）。
    public class ParcelItem
    {
        public int Id { get; set; }
        public int HouseholdId { get; set; }
        public string Carrier { get; set; } = string.Empty;
        public string? TrackingNumber { get; set; }
        public string Description { get; set; } = string.Empty;
        public DateTime ReceivedAt { get; set; }
        public int Status { get; set; }
        public string? PickedUpBy { get; set; }
        public DateTime? PickedUpAt { get; set; }
        public string? ReturnReason { get; set; }
        public DateTime? ReturnedAt { get; set; }

        // 由 ParcelService 透過 IHouseholdDirectory 填入（快遞模組不直接讀戶別資料表）。
        public string HouseholdLabel { get; set; } = string.Empty;
        public string StatusText => ParcelStatuses.GetText(Status);
    }

    // 後台列表篩選。日期是「收件日期」，含起訖兩天。
    public class ParcelFilter
    {
        public int? HouseholdId { get; set; }
        public int? Status { get; set; }
        public DateTime? ReceivedFrom { get; set; }
        public DateTime? ReceivedTo { get; set; }
        public string? Keyword { get; set; }                    // 物流業者、追蹤號碼、品項（部分相符）
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
    }

    // 「我的快遞」：這一戶的待領取件數與紀錄。沒有綁定戶別時 HasHousehold = false。
    public class MyParcelsView
    {
        public bool HasHousehold { get; set; }
        public string? HouseholdLabel { get; set; }
        public int PendingCount { get; set; }
        public PagedResult<ParcelItem> Parcels { get; set; } = new();
    }

    // 快遞模組的操作紀錄編號（300～399，見 AdminActionCatalog）。
    public static class ParcelAuditCodes
    {
        public const int RegisterParcel = 300;
        public const int MarkPickedUp = 301;
        public const int MarkReturned = 302;

        public const int TargetParcel = 300;

        public static void RegisterNames()
        {
            AdminActionCatalog.RegisterAction(RegisterParcel, "登記代收快遞");
            AdminActionCatalog.RegisterAction(MarkPickedUp, "快遞已領取");
            AdminActionCatalog.RegisterAction(MarkReturned, "快遞已退回");
            AdminActionCatalog.RegisterTarget(TargetParcel, "快遞");
        }
    }
}
