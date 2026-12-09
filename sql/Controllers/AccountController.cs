using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using sql.Models;
using sql.Services;

namespace sql.Controllers
{
    // AccountController 負責登入、登出與忘記密碼流程。
    // 真正的帳號規則放在 AccountService，這裡只負責表單與導頁。
    public class AccountController : Controller
    {
        private readonly AccountService _accountService;                    //注入帳號相關服務，供登入、註冊或帳號資料處理時使用
        private readonly CurrentUserService _currentUserService;            //注入目前登入者資訊服務，用來取得當前使用者身分與權限資料
        private readonly IWebHostEnvironment _environment;                  //判斷是否為開發環境，用來決定診斷端點能不能開放

        public AccountController(
            AccountService accountService,
            CurrentUserService currentUserService,
            IWebHostEnvironment environment)
        {
            _accountService = accountService;
            _currentUserService = currentUserService;
            _environment = environment;
        }

        public IActionResult Login()                                        //顯示登入頁；如果使用者已經登入，就直接導向對應頁面
        {
            var currentUser = _currentUserService.GetCurrentUser();         //取得目前_currentUserService登入者資訊，判斷是否已登入以及角色身分
            if (currentUser.IsAuthenticated)                                //如果目前IsAuthenticated是否已登入，就不需要再次顯示登入頁
            {
                return currentUser.IsManager                                //目前IsManager是否為管理者
                    ? RedirectToAction("Index", "Equipment")                //?ture  若是管理者，導向設備管理首頁 views(頁面,資料夾)
                    : RedirectToAction("Reservation", "Equipment");         //:false 若是一般使用者，導向設備預約頁面
            }

            return View(new LoginFormViewModel());                          //如果尚未登入，回傳LoginFormViewModel登入頁並建立空的登入表單模型
        }

        [HttpPost]                                                          //HttpPost標記 Login 方法是處理表單送出的 POST 請求
        [EnableRateLimiting(RateLimitPolicies.Auth)]                        //同一個 IP 每分鐘最多嘗試 10 次，防止暴力猜密碼
        public IActionResult Login(LoginFormViewModel form)                 //處理使用者送出的LoginFormViewModel登入資料
        {
            if (!ModelState.IsValid)                                        //其中任何一個欄位不符合上述規格，ModelState.IsValid 就會變成 false
            {
                form.ErrorMessage = "請完整輸入帳號與密碼。";
                return View(form);                                          //將原本的表單資料與錯誤訊息回傳到登入頁面
            }

            var loginResult = _accountService.ValidateLogin(form.UserName, form.Password ?? string.Empty);  //呼叫帳號服務驗證帳號密碼；若 Password 為 null，改用空字串避免錯誤
            if (!loginResult.Success || loginResult.User == null)           //如果登入失敗，或查不到對應使用者資料，就視為登入不成功
            {
                form.ErrorMessage = loginResult.ErrorMessage;               //把登入失敗原因寫回表單，提供畫面顯示
                return View(form);                                          //回到登入頁，讓使用者重新輸入
            }

            var user = loginResult.User;                                    //取得驗證成功後的使用者資料，方便後續寫入 Session
            HttpContext.Session.SetInt32("UserId", user.id);                //把登入者的 UserId 存進 Session，供後續辨識目前登入者
            HttpContext.Session.SetString("UserName", user.userName);       //把登入者的使用者名稱存進 Session，供頁面或邏輯使用
            HttpContext.Session.SetString("UserRole", user.role ?? "user"); //把登入者角色存進 Session；若角色為空，預設當成一般 user

            if (AccountDisplayHelper.IsManagerRole(user.role))              //如果登入者角色屬於管理者，導向管理用首頁
            {
                return RedirectToAction("Index", "Equipment");              //登入成功後進入設備管理頁
            }

            return RedirectToAction("Reservation", "Equipment");            //一般使用者登入成功後，導向設備預約頁面
        }

        public IActionResult Logout()                                       //處理使用者登出，清除目前登入狀態後回到登入頁
        {
            HttpContext.Session.Clear();                                    //清空 Session 內所有登入相關資料，讓目前使用者登出
            return RedirectToAction("Login");                               //登出完成後，導回登入頁面
        }

        public IActionResult Register()                                     //註冊入口導向舊有的新增帳號頁面
        {
            return RedirectToAction("addAccount", "Home");                  //把註冊流程轉交給 HomeController 的 addAccount 動作處理
        }

        public IActionResult ForgotPassword()                               //顯示忘記密碼頁面，提供使用者輸入查詢或重設資料
        {
            return View(new ForgotPasswordFormViewModel());                 //建立空的忘記密碼表單模型並回傳畫面
        }

        [HttpGet]                                                           //HttpGet標記 是處理 GET 請求，用來取得密碼重設寄信的偵錯資訊
        public IActionResult PasswordResetEmailDebug()                      //回傳密碼重設寄信流程的診斷資料，方便除錯或檢查設定狀態
        {
            // 診斷資料包含寄件信箱、寄信密碼長度、私密設定檔是否存在，屬於敏感資訊。
            // 只允許「開發環境 + 管理員」查看；其他情況一律回 404，讓外部無法得知這個端點存在。
            if (!_environment.IsDevelopment() || !_currentUserService.IsManager())
            {
                return NotFound();
            }

            var diagnostic = _accountService.GetPasswordResetEmailDiagnosticInfo();  //從帳號服務取得密碼重設郵件相關的診斷資訊
            return Json(diagnostic);                                        //把診斷資料轉成 JSON 回傳給前端或測試工具
        }

        [HttpPost]
        [EnableRateLimiting(RateLimitPolicies.Auth)]                        //申請驗證碼與重設密碼都算次數，防止暴力猜驗證碼或大量寄信
        public IActionResult ForgotPassword(ForgotPasswordFormViewModel form)//根據表單目前的步驟，決定要處理寄送重設申請還是實際重設密碼
        {
            return form.Step == "reset"
                ? HandleResetPassword(form)                                 //如果目前步驟是 reset，代表使用者正在提交新密碼，交給重設密碼流程處理
                : HandleRequestPasswordReset(form);                         //否則視為申請重設密碼，交給寄送重設資訊流程處理
        }

        private IActionResult HandleRequestPasswordReset(ForgotPasswordFormViewModel form)  ////處理忘記密碼第一步，先依電子郵箱申請密碼重設
        {
            if (string.IsNullOrWhiteSpace(form.Email))                      //如果使用者沒有輸入電子郵箱，就無法進行密碼重設申請
            {
                form.ErrorMessage = "請輸入註冊時使用的電子郵箱。";
                form.Step = "request";                                      //把流程步驟維持在申請重設階段，讓畫面顯示正確表單
                return View(form);                                          //回到同一頁並顯示錯誤訊息
            }

            var result = _accountService.RequestPasswordReset(form.Email);  //呼叫帳號服務，依輸入的電子郵箱建立密碼重設申請
            if (!result.Success)
            {
                form.ErrorMessage = result.Message;                         //把服務層回傳的失敗原因顯示給使用者
                form.Step = "request";
                return View(form);                                          //回傳畫面並保留目前表單內容
            }

            form.SuccessMessage = result.Message;                           //把申請成功訊息寫入表單，提供畫面提示使用者
            form.DebugCode = result.DebugCode;                              //將除錯用的重設代碼放入表單，方便測試或開發環境驗證流程
            form.Step = "reset";                                            //申請成功後切換到重設密碼步驟，讓畫面顯示新密碼輸入區塊
            return View(form);                                              //回傳同一頁，但改為顯示重設密碼階段的內容
        }

        private IActionResult HandleResetPassword(ForgotPasswordFormViewModel form)//處理忘記密碼第二步，驗證資料後 重設使用者密碼
        {
            if (string.IsNullOrWhiteSpace(form.Email) ||                    //電子郵箱空白
                string.IsNullOrWhiteSpace(form.VerificationCode) ||         //驗證碼空白
                string.IsNullOrWhiteSpace(form.NewPassword) ||              //新密碼空白
                string.IsNullOrWhiteSpace(form.ConfirmPassword))            //確認密碼空白
            {
                form.ErrorMessage = "請完整輸入電子郵箱、驗證碼與新密碼。"; //排除掉欄位空白情況 有空白提交會報錯
                form.Step = "reset";
                return View(form);
            }

            if (form.NewPassword != form.ConfirmPassword)                   //驗證新密碼與確認密碼是否一致，不一致報錯
            {
                form.ErrorMessage = "確認密碼與新密碼不一致。";
                form.Step = "reset";
                return View(form);
            }

            var result = _accountService.ResetPassword(form.Email, form.VerificationCode, form.NewPassword);//呼叫帳號服務，依電子郵箱、驗證碼與新密碼執行重設
            if (!result.Success)
            {
                form.ErrorMessage = result.Message;
                form.Step = "reset";
                return View(form);
            }

            return View(new ForgotPasswordFormViewModel                     //重設成功後回傳新的表單模型，讓畫面回到申請重設的初始狀態
            {
                Email = form.Email,                                         // 保留使用者剛剛輸入的電子郵箱，方便畫面顯示或後續再次操作
                SuccessMessage = result.Message,                            //顯示密碼重設成功訊息，提示使用者操作已完成
                Step = "request"
            });
        }
        /* 舊程式碼 先關閉
        public bool IsCurrentUserManager()                                  //判斷目前登入者是否具有管理者權限
        {
            return _currentUserService.IsManager();                         //直接透過目前使用者服務判斷角色是否屬於管理者
        }

        public (int? userId, string userName, string role) GetCurrentUser() //取得目前登入者的基本資訊，並以 tuple 形式回傳
        {
            var currentUser = _currentUserService.GetCurrentUser();         //先從目前使用者服務讀取完整的登入者資料物件
            return (currentUser.UserId, currentUser.UserName, currentUser.Role); //只取出目前需要的 UserId、UserName、Role，組成 tuple 回傳
        }
        */
    }
}

