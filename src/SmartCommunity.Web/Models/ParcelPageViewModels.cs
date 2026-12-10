namespace SmartCommunity.Web.Models
{
    // 我的快遞頁（住戶）。
    public class MyParcelsPageViewModel
    {
        public MyParcelsView View { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

    // 快遞管理頁（管理員）。
    public class ParcelManagementPageViewModel
    {
        public ParcelFilter Filter { get; set; } = new();
        public PagedResult<ParcelItem> QueryResult { get; set; } = new();
        public IReadOnlyList<HouseholdSummary> Households { get; set; } = Array.Empty<HouseholdSummary>();
        public string CurrentUserName { get; set; } = string.Empty;
    }
}
