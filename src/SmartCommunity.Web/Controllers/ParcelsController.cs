using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Web.Controllers
{
    // 快遞代收的頁面（第 4 階段模組三）。
    // - Mine：我的快遞（所有登入者），同一戶的成員看到同一份清單。
    // - Manage：快遞管理（只有管理員）。登記、標記領取 / 退回由頁面上的 JavaScript 呼叫 AdminParcelsApiController；
    //   匯出 CSV 直接連到 api/admin/parcels/export。
    public class ParcelsController : AppControllerBase
    {
        private readonly ParcelService _parcelService;

        public ParcelsController(ParcelService parcelService, CurrentUserService currentUserService)
            : base(currentUserService)
        {
            _parcelService = parcelService;
        }

        [Authorize]
        public IActionResult Mine([FromQuery] int page = 1)
        {
            var currentUser = GetCurrentUserInfo();
            return View(new MyParcelsPageViewModel
            {
                View = _parcelService.GetMyParcels(currentUser, page),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            });
        }

        [Authorize(Policy = AppAuthentication.ManagerPolicy)]
        public IActionResult Manage([FromQuery] ParcelFilter filter)
        {
            return View(new ParcelManagementPageViewModel
            {
                Filter = filter,
                QueryResult = _parcelService.GetParcels(filter),
                Households = _parcelService.GetHouseholdOptions(),
                CurrentUserName = GetCurrentUserInfo().UserName
            });
        }
    }
}
