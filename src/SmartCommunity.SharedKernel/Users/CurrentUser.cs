namespace SmartCommunity.SharedKernel.Users
{
    // CurrentUser：程式執行中的「目前登入者」資料（不是資料表）。
    //
    // 為什麼放在 SharedKernel：
    // 預約、排隊等模組都需要知道「是誰在操作」，但不應該為此參照帳號模組或網站。
    // 所以這裡只放純資料；從 Cookie 讀出登入者的 CurrentUserService（依賴 HttpContext）留在網站。
    public class CurrentUser
    {
        public static CurrentUser Anonymous => new();                                       //建立一個匿名使用者物件，提供未登入情況統一使用

        public int? UserId { get; init; }
        public string UserName { get; init; } = string.Empty;
        public string Role { get; init; } = "user";

        // 把常用判斷包成屬性，避免每次都自己寫一長串 if。
        public bool IsAuthenticated => UserId.HasValue && !string.IsNullOrEmpty(UserName);  //只要 UserId 有值，且 UserName 不是空的，就視為已登入
        public bool IsManager => UserRoles.IsManagerRole(Role);                             //角色是 manager 或 admin（不分大小寫）就視為管理者，和授權 Policy 同一套規則

        // 目前是過渡做法：
        // 雖然長期目標要改成會員主鍵，但舊資料仍以 UserName 當預約 / 排隊識別。
        // 先集中成一個屬性，之後要改時只要改少數地方。
        public string ReservationUserKey => UserName;                                       //預約系統中用來識別目前使用者的鍵值，直接使用 UserName 作為判斷依據
    }

    // 角色規則：全站「誰算管理者」只在這裡定義一次（授權 Policy、頁面顯示、CurrentUser 都呼叫它）。
    // 之後要新增角色（例如物業人員），改這裡即可。
    public static class UserRoles
    {
        public static bool IsManagerRole(string? role)
        {
            return string.Equals(role, "manager", StringComparison.OrdinalIgnoreCase)
                || string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase);
        }
    }
}
