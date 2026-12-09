using Microsoft.AspNetCore.Http;
using System.Security.Claims;

namespace sql.Services
{
    // 這個 Service 專門負責整理「目前登入者」資訊。
    // 以前每個地方自己讀 Session，久了會很亂；現在統一集中在這裡。
    public class CurrentUserService
    {
        //透過建構子注入 IHttpContextAccessor，供後續取得目前請求的使用者資訊與 HttpContext
        private readonly IHttpContextAccessor _httpContextAccessor;

        public CurrentUserService(IHttpContextAccessor httpContextAccessor)
        {
            _httpContextAccessor = httpContextAccessor;
        }

        // 把認證 Cookie 裡的登入者資訊（Claims）整理成一個比較好用的 CurrentUser 物件。
        // 新手可以把它想成：把分散的資料組成一張完整的登入者資料卡。
        // 資料來源是 AppAuthentication.SignInAsync 登入時寫入的 Claims；之後要多帶欄位，兩邊一起加。
        public CurrentUser GetCurrentUser()
        {
            var principal = _httpContextAccessor.HttpContext?.User;
            if (principal?.Identity?.IsAuthenticated != true)
            {
                return CurrentUser.Anonymous;                                       //沒有有效的認證 Cookie，視為匿名使用者
            }

            var userIdText = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            var userName = principal.FindFirstValue(ClaimTypes.Name);
            if (!int.TryParse(userIdText, out var userId) || string.IsNullOrEmpty(userName))
            {
                return CurrentUser.Anonymous;                                       //資料不完整，不當成已登入，避免後續流程誤判
            }

            return new CurrentUser
            {
                UserId = userId,
                UserName = userName,
                Role = principal.FindFirstValue(ClaimTypes.Role) ?? "user"
            };
        }

        public bool IsAuthenticated()
        {
            return GetCurrentUser().IsAuthenticated;
        }

        public bool IsManager()
        {
            return GetCurrentUser().IsManager;
        }
    }

    // 這個類別不是資料表，而是程式執行中的登入者模型。
    public class CurrentUser
    {
        public static CurrentUser Anonymous => new();                                       //建立一個匿名使用者物件，提供未登入情況統一使用

        public int? UserId { get; init; }
        public string UserName { get; init; } = string.Empty;
        public string Role { get; init; } = "user";

        // 把常用判斷包成屬性，避免每次都自己寫一長串 if。
        public bool IsAuthenticated => UserId.HasValue && !string.IsNullOrEmpty(UserName);  //只要 UserId 有值，且 UserName 不是空的，就視為已登入
        public bool IsManager => sql.Models.AccountDisplayHelper.IsManagerRole(Role);        //角色是 manager 或 admin（不分大小寫）就視為管理者，和授權 Policy 同一套規則

        // 目前是過渡做法：
        // 雖然長期目標要改成會員主鍵，但舊資料仍以 UserName 當預約 / 排隊識別。
        // 先集中成一個屬性，之後要改時只要改少數地方。
        public string ReservationUserKey => UserName;                                       //預約系統中用來識別目前使用者的鍵值，直接使用 UserName 作為判斷依據
    }
}
