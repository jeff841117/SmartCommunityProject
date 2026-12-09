using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers
{
    // 住戶／房號的頁面（第 4 階段模組一）。
    // - Index：住戶管理（只有管理員）。沒登入導向登入頁；一般會員導回預約頁（AppAuthentication 的 AccessDeniedPath）。
    // - Mine：我的住戶（所有登入者）。
    // 頁面只負責顯示；新增、編輯、成員異動由頁面上的 JavaScript 呼叫 HouseholdsApiController，規則都在 HouseholdService。
    public class HouseholdsController : AppControllerBase
    {
        private readonly HouseholdService _householdService;

        public HouseholdsController(HouseholdService householdService, CurrentUserService currentUserService)
            : base(currentUserService)
        {
            _householdService = householdService;
        }

        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult Index([FromQuery] HouseholdFilter filter)
        {
            var viewModel = new HouseholdManagementPageViewModel
            {
                Filter = filter,
                QueryResult = _householdService.GetHouseholds(filter),
                Buildings = _householdService.GetBuildings(),
                CurrentUserName = GetCurrentUserInfo().UserName
            };

            return View(viewModel);
        }

        [Authorize]
        public IActionResult Mine()
        {
            var currentUser = GetCurrentUserInfo();
            return View(new MyHouseholdPageViewModel
            {
                Household = _householdService.GetMyHousehold(currentUser),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            });
        }
    }
}
