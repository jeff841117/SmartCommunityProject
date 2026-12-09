namespace SmartCommunity.Web.Models
{
    // 住戶管理頁（管理員）：列表由伺服器畫好，新增、編輯、管理成員等按鈕呼叫 /api/households（見 wwwroot/js/households.js）。
    public class HouseholdManagementPageViewModel
    {
        public HouseholdFilter Filter { get; set; } = new();
        public HouseholdQueryResult QueryResult { get; set; } = new();
        public List<string> Buildings { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
    }

    // 我的住戶頁（所有登入者）。
    public class MyHouseholdPageViewModel
    {
        public MyHouseholdView Household { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }
}
