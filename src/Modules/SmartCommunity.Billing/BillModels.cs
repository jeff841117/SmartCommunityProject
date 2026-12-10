using System.Globalization;

namespace SmartCommunity.Billing
{
    // 帳單模組的資料模型（第 4 階段模組四）。資料表欄位見 Database/Migrations/0009_AddBills.sql。

    // 帳單類型。資料庫存數字，畫面顯示中文。要新增類型（例如瓦斯費）：在這裡加常數與 Names 的一筆，選單會自動出現。
    public static class BillTypes
    {
        public const int ManagementFee = 1;
        public const int Water = 2;
        public const int Electricity = 3;

        public static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
        {
            [ManagementFee] = "管理費",
            [Water] = "水費",
            [Electricity] = "電費"
        };

        public static string GetText(int type) => Names.TryGetValue(type, out var text) ? text : "其他";
    }

    // 資料庫存的狀態只有未繳、已繳；「逾期」由日期算出來（未繳且今天已超過繳費期限）。
    public static class BillStatuses
    {
        public const int Unpaid = 1;
        public const int Paid = 2;
    }

    // 後台篩選與畫面顯示用的狀態（包含算出來的「逾期」）。
    public static class BillDisplayStatuses
    {
        public const string Unpaid = "unpaid";     // 未繳（包含逾期）
        public const string Overdue = "overdue";   // 只看逾期
        public const string Paid = "paid";         // 已繳

        public static readonly IReadOnlyDictionary<string, string> FilterNames = new Dictionary<string, string>
        {
            [Unpaid] = "未繳（含逾期）",
            [Overdue] = "逾期",
            [Paid] = "已繳"
        };
    }

    public static class PaymentMethods
    {
        public const int Cash = 1;
        public const int Transfer = 2;

        public static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
        {
            [Cash] = "現金",
            [Transfer] = "轉帳"
        };

        public static string GetText(int? method) => method.HasValue && Names.TryGetValue(method.Value, out var text) ? text : string.Empty;
    }

    // 單筆新增帳單的輸入。驗證都在 BillService（頁面與 API 共用同一套中文訊息）。
    public class BillInput
    {
        public int? HouseholdId { get; set; }
        public string? Period { get; set; }                     // 帳期，例如「2027-01」
        public int? BillType { get; set; }
        public decimal? Amount { get; set; }
        public DateTime? DueDate { get; set; }
    }

    // 批次產生某個帳期所有啟用中戶別的管理費（每戶同一個金額）。
    public class BillBatchInput
    {
        public string? Period { get; set; }
        public decimal? Amount { get; set; }
        public DateTime? DueDate { get; set; }
    }

    // 批次產生的結果：新增幾戶、略過幾戶（這一期已經有管理費帳單）。
    public class BillBatchResult
    {
        public string Period { get; set; } = string.Empty;
        public int CreatedCount { get; set; }
        public int SkippedCount { get; set; }
    }

    // 標記已繳：繳費方式必填；繳費日期留白代表今天。
    public class BillPaymentInput
    {
        public int? PaymentMethod { get; set; }
        public DateTime? PaidDate { get; set; }
    }

    // 一筆帳單（後台列表、我的帳單共用）。
    public class BillItem
    {
        public int Id { get; set; }
        public int HouseholdId { get; set; }
        public string Period { get; set; } = string.Empty;
        public int BillType { get; set; }
        public decimal Amount { get; set; }
        public DateTime DueDate { get; set; }
        public int Status { get; set; }
        public int? PaymentMethod { get; set; }
        public DateTime? PaidDate { get; set; }

        // 下面兩個由 BillService 填入：戶別名稱透過 IHouseholdDirectory 查；逾期需要「今天」才算得出來。
        public string HouseholdLabel { get; set; } = string.Empty;
        public bool IsOverdue { get; set; }

        public string BillTypeText => BillTypes.GetText(BillType);
        public string StatusText => Status == BillStatuses.Paid ? "已繳" : IsOverdue ? "逾期" : "未繳";
        public string PaymentMethodText => PaymentMethods.GetText(PaymentMethod);
        public string AmountText => BillAmount.Format(Amount);
    }

    public static class BillAmount
    {
        // 金額顯示，例如「NT$ 1,500」「NT$ 320.50」：整數不顯示小數，有小數才顯示兩位。
        public static string Format(decimal amount) =>
            "NT$ " + amount.ToString(amount == decimal.Truncate(amount) ? "N0" : "N2", CultureInfo.InvariantCulture);
    }

    // 後台列表篩選。
    public class BillFilter
    {
        public string? Period { get; set; }                     // 帳期，例如「2027-01」
        public int? BillType { get; set; }
        public string? Status { get; set; }                     // unpaid / overdue / paid；空白代表全部
        public int? HouseholdId { get; set; }
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
    }

    // 「我的帳單」：這一戶的未繳總額與帳單。沒有綁定戶別時 HasHousehold = false。
    public class MyBillsView
    {
        public bool HasHousehold { get; set; }
        public string? HouseholdLabel { get; set; }
        public int UnpaidCount { get; set; }
        public int OverdueCount { get; set; }
        public decimal UnpaidTotal { get; set; }
        public string UnpaidTotalText => BillAmount.Format(UnpaidTotal);
        public PagedResult<BillItem> Bills { get; set; } = new();
    }

    // 未繳統計（我的帳單、側邊欄件數）。
    public class UnpaidSummary
    {
        public int UnpaidCount { get; set; }
        public int OverdueCount { get; set; }
        public decimal UnpaidTotal { get; set; }
    }

    // 帳單模組的操作紀錄編號（400～499，見 AdminActionCatalog）。
    public static class BillAuditCodes
    {
        public const int CreateBill = 400;
        public const int BatchCreateBills = 401;
        public const int MarkPaid = 402;
        public const int DeleteBill = 403;

        public const int TargetBill = 400;

        public static void RegisterNames()
        {
            AdminActionCatalog.RegisterAction(CreateBill, "新增帳單");
            AdminActionCatalog.RegisterAction(BatchCreateBills, "批次產生帳單");
            AdminActionCatalog.RegisterAction(MarkPaid, "帳單標記已繳");
            AdminActionCatalog.RegisterAction(DeleteBill, "刪除帳單");
            AdminActionCatalog.RegisterTarget(TargetBill, "帳單");
        }
    }
}
