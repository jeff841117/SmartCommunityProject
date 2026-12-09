using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers
{
    public class HomeController : AppControllerBase
    {
        private readonly ILogger<HomeController> _logger;
        private readonly AccountService _accountService;
        private readonly AdminActionLogService _adminActionLogService;

        private readonly TaiwanClock _clock;

        public HomeController(
            ILogger<HomeController> logger,
            AccountService accountService,
            AdminActionLogService adminActionLogService,
            CurrentUserService currentUserService,
            TaiwanClock clock)
            : base(currentUserService)
        {
            _clock = clock;   // 台灣時間來源（見 Services/TaiwanClock.cs）
            _logger = logger;
            _accountService = accountService;
            _adminActionLogService = adminActionLogService;
        }

        public IActionResult Index([FromQuery] AccountManagementFilter filter)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var currentUser = GetCurrentUserInfo();
            var viewModel = new AccountManagementPageViewModel
            {
                Filter = filter,
                QueryResult = _accountService.GetAccounts(filter),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            };

            return View(viewModel);
        }

        public IActionResult AdminActionLogs([FromQuery] AdminActionLogFilter filter)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var currentUser = GetCurrentUserInfo();

            var viewModel = new AdminActionLogPageViewModel
            {
                Filter = filter,
                ActionTypeOptions = AdminActionLogDisplayHelper.GetActionTypeOptions(),
                TargetTypeOptions = AdminActionLogDisplayHelper.GetTargetTypeOptions(),
                QueryResult = _adminActionLogService.GetLogs(filter),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            };

            return View(viewModel);
        }

        public IActionResult ExportAdminActionLogs([FromQuery] AdminActionLogFilter filter)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var fileBytes = _adminActionLogService.ExportLogsAsCsv(filter);
            var fileName = $"admin-action-logs-{_clock.Now:yyyyMMdd-HHmmss}.csv";
            return File(fileBytes, "text/csv; charset=utf-8", fileName);
        }

        [HttpPost]
        public JsonResult UpdateAccount(UpdateAccountFormViewModel form)
        {
            if (EnsureManagerRedirect() != null)
            {
                return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
            }

            if (!ModelState.IsValid)
            {
                var firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message));

                return Json(ApiResponseFactory.OperationFailure(firstError ?? "請確認更新欄位是否填寫正確"));
            }

            var updatedUser = new account
            {
                id = form.Id,
                password = form.Password ?? string.Empty,
                age = form.Age,
                email = form.Email,
                phone = form.Phone
            };

            var result = _accountService.UpdateAccount(updatedUser);
            return Json(result);
        }

        [HttpPost]
        public JsonResult ToggleAccountStatus(int id, bool isActive)
        {
            if (EnsureManagerRedirect() != null)
            {
                return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
            }

            var currentUser = GetCurrentUserInfo();
            // 直接用編號查目標帳號。原本從 GetAllAccounts 清單裡找，但清單最多 100 筆，帳號一多就找不到後面的人。
            var targetUser = _accountService.GetAccountById(id);
            if (targetUser == null)
            {
                return Json(ApiResponseFactory.OperationFailure("找不到要更新的帳號"));
            }

            // 用帳號編號判斷是不是自己（編號唯一且不會改，比比對帳號名稱更直接）。
            if (!isActive && targetUser.id == currentUser.UserId)
            {
                return Json(ApiResponseFactory.OperationFailure("不能停用目前登入中的帳號"));
            }

            var result = _accountService.ToggleAccountStatus(id, isActive);
            return Json(result);
        }

        public IActionResult addAccount()
        {
            // 前台註冊頁需要允許未登入使用者進入，否則從登入頁點「註冊新帳號」
            // 會被基底權限檢查重新導回登入頁，看起來像按鈕沒有反應。
            // 註冊建立的帳號角色固定是 user（見下方 POST），不會因此取得管理權限。
            return View(new AddAccountFormViewModel());
        }

        [HttpPost]
        public JsonResult CreateAccountModal(AddAccountFormViewModel form)
        {
            if (EnsureManagerRedirect() != null)
            {
                return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
            }

            if (!ModelState.IsValid)
            {
                var firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message));

                return Json(ApiResponseFactory.OperationFailure(firstError ?? "請確認帳號資料是否填寫正確"));
            }

            var user = new account
            {
                userName = form.UserName,
                password = form.Password ?? string.Empty,
                age = form.Age,
                email = form.Email,
                phone = form.Phone,
                role = "user",
                isActive = true
            };

            // 重複帳號 / email 等檢查與訊息都在 AccountService.CreateAccount，前台註冊共用同一套。
            return Json(_accountService.CreateAccount(user));
        }

        [HttpPost]
        [EnableRateLimiting(RateLimitPolicies.Auth)]   // 公開註冊：同一個 IP 每分鐘最多 10 次（與登入共用額度），避免被大量灌帳號
        public IActionResult addAccount(AddAccountFormViewModel form)
        {
            // 公開註冊：不檢查登入身分；表單仍受全站 CSRF 驗證保護。
            if (!ModelState.IsValid)
            {
                // 顯示第一個欄位錯誤（例如「帳號最多 20 個字元」），讓使用者知道要改哪裡。
                form.ErrorMessage = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message))
                    ?? "請確認表單欄位是否填寫正確";
                return View(form);
            }

            var user = new account
            {
                userName = form.UserName,
                password = form.Password ?? string.Empty,
                age = form.Age,
                email = form.Email,
                phone = form.Phone,
                role = "user",
                isActive = true
            };

            var created = _accountService.CreateAccount(user);
            if (!created.Success)
            {
                form.ErrorMessage = created.Message;   // 例如「這個帳號名稱已經有人使用，請換一個。」
                return View(form);
            }

            return RedirectToAction("Login", "Account");
        }

        public IActionResult Privacy()
        {
            return View();
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }
    }
}


