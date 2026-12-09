using Microsoft.AspNetCore.Mvc;

namespace SmartCommunity.Web.Controllers
{
    public class ReservationController : Controller
    {
        public IActionResult Index()
        {
            return View();
        }
    }
}
