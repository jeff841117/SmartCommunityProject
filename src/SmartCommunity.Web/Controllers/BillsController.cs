using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers
{
    // 社區帳單的頁面（第 4 階段模組四）。
    // - Mine：我的帳單（所有登入者），同一戶的成員看到同一份，逾期的用醒目樣式標示。
    // - Manage：帳單管理（只有管理員）。新增、批次產生、標記已繳、刪除由頁面上的 JavaScript 呼叫 AdminBillsApiController；
    //   匯出 CSV 直接連到 api/admin/bills/export。
    public class BillsController : AppControllerBase
    {
        private readonly BillService _billService;
        private readonly TaiwanClock _clock;

        public BillsController(BillService billService, CurrentUserService currentUserService, TaiwanClock clock)
            : base(currentUserService)
        {
            _billService = billService;
            _clock = clock;
        }

        [Authorize]
        public IActionResult Mine([FromQuery] int page = 1)
        {
            var currentUser = GetCurrentUserInfo();
            return View(new MyBillsPageViewModel
            {
                View = _billService.GetMyBills(currentUser, page),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            });
        }

        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult Manage([FromQuery] BillFilter filter)
        {
            // 表單預設值：批次產生「下個月」的管理費，繳費期限是那個月的 15 日。
            var nextMonth = new DateTime(_clock.Now.Year, _clock.Now.Month, 1).AddMonths(1);
            return View(new BillManagementPageViewModel
            {
                Filter = filter,
                QueryResult = _billService.GetBills(filter),
                Households = _billService.GetHouseholdOptions(),
                DefaultPeriod = nextMonth.ToString("yyyy-MM"),
                DefaultDueDate = nextMonth.AddDays(14).ToString("yyyy-MM-dd"),
                Today = _clock.Now.ToString("yyyy-MM-dd"),
                CurrentUserName = GetCurrentUserInfo().UserName
            });
        }
    }
}
