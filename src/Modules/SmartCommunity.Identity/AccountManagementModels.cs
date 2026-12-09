namespace SmartCommunity.Identity
{
    // 帳號管理的查詢條件、查詢結果、選項與顯示文字（原本放在網站的 PageViewModels.cs）。
    // 帳號 Repository / Service 會用到，所以跟著帳號模組；頁面專用的 ViewModel 仍留在網站。

    public class AccountManagementFilter
    {
        public string SearchField { get; set; } = "userName";
        public string? Keyword { get; set; }
        public bool ExactMatch { get; set; }
        public string? Role { get; set; }
        public string? Status { get; set; }
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 10;
    }

    public class AccountManagementQueryResult
    {
        public List<account> Items { get; set; } = new();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }

        public int TotalPages => PageSize <= 0
            ? 1
            : (int)Math.Ceiling(TotalCount / (double)PageSize);

        public bool HasPreviousPage => Page > 1;
        public bool HasNextPage => Page < TotalPages;
    }

    public class AccountManagementOption
    {
        public string Value { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    public static class AccountManagementOptions
    {
        public static List<AccountManagementOption> GetSearchFieldOptions()
        {
            return
            [
                new AccountManagementOption { Value = "userName", Text = "帳號" },
                new AccountManagementOption { Value = "email", Text = "電子郵箱" },
                new AccountManagementOption { Value = "phone", Text = "手機號碼" }
            ];
        }

        public static List<AccountManagementOption> GetRoleOptions()
        {
            return
            [
                new AccountManagementOption { Value = "manager-group", Text = "管理員" },
                new AccountManagementOption { Value = "user", Text = "普通會員" }
            ];
        }

        public static List<AccountManagementOption> GetStatusOptions()
        {
            return
            [
                new AccountManagementOption { Value = "active", Text = "啟用" },
                new AccountManagementOption { Value = "inactive", Text = "停用" }
            ];
        }
    }

    public static class AccountDisplayHelper
    {
        // 規則本身定義在 SharedKernel 的 UserRoles，這裡轉呼叫，既有呼叫端不用改。
        public static bool IsManagerRole(string? role) => UserRoles.IsManagerRole(role);

        public static string GetRoleText(string? role)
        {
            return IsManagerRole(role) ? "管理員" : "普通會員";
        }

        public static string GetStatusText(bool isActive)
        {
            return isActive ? "啟用" : "停用";
        }
    }
}
