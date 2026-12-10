namespace SmartCommunity.Web.Models
{
    // 我的帳單頁（住戶）。
    public class MyBillsPageViewModel
    {
        public MyBillsView View { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

    // 帳單管理頁（管理員）。
    public class BillManagementPageViewModel
    {
        public BillFilter Filter { get; set; } = new();
        public PagedResult<BillItem> QueryResult { get; set; } = new();
        public IReadOnlyList<HouseholdSummary> Households { get; set; } = Array.Empty<HouseholdSummary>();

        // 新增 / 批次產生表單的預設值（下個月、該月 15 日繳費），以及標記已繳的預設日期（今天）。
        public string DefaultPeriod { get; set; } = string.Empty;
        public string DefaultDueDate { get; set; } = string.Empty;
        public string Today { get; set; } = string.Empty;
        public string CurrentUserName { get; set; } = string.Empty;
    }
}
