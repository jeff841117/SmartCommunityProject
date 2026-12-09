using Microsoft.AspNetCore.Http;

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

        // 把 Session 中的欄位整理成一個比較好用的 CurrentUser 物件。
        // 新手可以把它想成：把分散的資料組成一張完整的登入者資料卡。
        public CurrentUser GetCurrentUser()
        {
            var httpContext = _httpContextAccessor.HttpContext;                     //先確認目前有 HttpContext，若沒有則視為匿名使用者
            if (httpContext == null)
            {
                return CurrentUser.Anonymous;                                       //匿名使用者
            }

            var userId = httpContext.Session.GetInt32("UserId");                    //從 Session 讀取目前登入者的 UserId
            var userName = httpContext.Session.GetString("UserName");               //從 Session 讀取目前登入者的 UserName
            var userRole = httpContext.Session.GetString("UserRole") ?? "user";     //從 Session 取得使用者角色，若沒有設定則預設為一般 user

            if (userId == null || string.IsNullOrEmpty(userName))                   //如果目前沒有 UserId，或使用者名稱是空的，代表尚未取得有效登入資訊
            {
                return CurrentUser.Anonymous;                                       //回傳匿名使用者，避免後續流程誤判為已登入
            }
            //建立並回傳目前登入者的使用者資訊物件
            return new CurrentUser
            {
                UserId = userId.Value,                                              //把 Session 內的 UserId 指定給 CurrentUser
                UserName = userName,                                                //把 Session 內的使用者名稱指定給 CurrentUser
                Role = userRole                                                     //把 Session 內的角色身分指定給 CurrentUser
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
        public bool IsManager => Role == "manager" || Role == "admin";                      //如果角色是 manager 或 admin，就視為具備管理權限

        // 目前是過渡做法：
        // 雖然長期目標要改成會員主鍵，但舊資料仍以 UserName 當預約 / 排隊識別。
        // 先集中成一個屬性，之後要改時只要改少數地方。
        public string ReservationUserKey => UserName;                                       //預約系統中用來識別目前使用者的鍵值，直接使用 UserName 作為判斷依據
    }
}
