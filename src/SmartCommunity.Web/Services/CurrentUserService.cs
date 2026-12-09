using Microsoft.AspNetCore.Http;
using System.Security.Claims;

namespace SmartCommunity.Web.Services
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

    // CurrentUser（目前登入者的資料類別）已搬到 SharedKernel/Users/CurrentUser.cs，讓各模組不用參照網站就能使用。
}
