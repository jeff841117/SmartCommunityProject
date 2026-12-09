using Microsoft.AspNetCore.Mvc;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;
using System.Diagnostics;

namespace SmartCommunity.Web.Controllers
{
    // EquipmentController 是設備、預約、排隊相關的主要入口。
    // 這次重構的重點之一，是把設備操作也收斂到 EquipmentService，
    // 讓 Controller 更專心處理請求與回應。
    public class EquipmentController : AppControllerBase
    {
        private readonly ILogger<EquipmentController> _logger;
        private readonly EquipmentService _equipmentService;
        private readonly ReservationService _reservationService;
        private readonly QueueService _queueService;
        private readonly FutureReservationPlanningService _futureReservationPlanningService;
        private readonly CurrentUserService _currentUserService;

        private readonly TaiwanClock _clock;

        public EquipmentController(
            ILogger<EquipmentController> logger,
            EquipmentService equipmentService,
            ReservationService reservationService,
            QueueService queueService,
            FutureReservationPlanningService futureReservationPlanningService,
            CurrentUserService currentUserService,
            TaiwanClock clock)
            : base(currentUserService)
        {
            _clock = clock;   // 台灣時間來源（見 Services/TaiwanClock.cs）
            _logger = logger;
            _equipmentService = equipmentService;
            _reservationService = reservationService;
            _queueService = queueService;
            _futureReservationPlanningService = futureReservationPlanningService;
            _currentUserService = currentUserService;
        }

        public IActionResult Index()
        {
            // 先檢查是否需要將目前使用者重新導向，若需要則直接返回，不再執行後續流程
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var currentUser = GetCurrentUserInfo();

            var viewModel = new EquipmentManagementPageViewModel
            {
                Equipments = _equipmentService.GetAllEquipments(),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            };

            return View(viewModel);
        }

        public IActionResult ReservationDashboard([FromQuery] ReservationDashboardFilter filter)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var currentUser = GetCurrentUserInfo();

            var viewModel = new ReservationManagementPageViewModel
            {
                Filter = filter,
                ScheduledStatusOptions = ReservationDashboardFilterOptions.GetScheduledStatusOptions(),
                WaitingQueueTypeOptions = ReservationDashboardFilterOptions.GetWaitingQueueTypeOptions(),
                Dashboard = _reservationService.GetReservationDashboard(filter),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            };

            return View(viewModel);
        }

        public IActionResult ExportReservationDashboard([FromQuery] ReservationDashboardFilter filter)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var fileBytes = _reservationService.ExportReservationDashboardAsCsv(filter);
            var fileName = $"reservation-dashboard-{_clock.Now:yyyyMMdd-HHmmss}.csv";
            return File(fileBytes, "text/csv; charset=utf-8", fileName);
        }

        [HttpGet]
        public JsonResult GetEquipmentReservationChain(byte equipmentId)
        {
            try
            {
                if (!_currentUserService.IsManager())
                {
                    return Json(ApiResponseFactory.DataFailure<EquipmentReservationChainResponse>("您沒有管理員權限"));
                }

                var chain = _reservationService.GetEquipmentReservationChain(equipmentId);
                return Json(ApiResponseFactory.DataSuccess(chain));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "取得設備 {EquipmentId} 預約鏈資訊時發生錯誤", equipmentId);
                return Json(ApiResponseFactory.DataFailure<EquipmentReservationChainResponse>(
                    ApiExceptionTranslator.ToUserMessage(ex, ex.Message)));
            }
        }

        public IActionResult ExportEquipmentReservationChain(byte equipmentId)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var fileBytes = _reservationService.ExportEquipmentReservationChainAsCsv(equipmentId);
            var fileName = $"equipment-chain-{equipmentId}-{_clock.Now:yyyyMMdd-HHmmss}.csv";
            return File(fileBytes, "text/csv; charset=utf-8", fileName);
        }

        public IActionResult addEquipment()
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            return View(new AddEquipmentFormViewModel());
        }

        [HttpPost]
        public JsonResult CreateEquipmentModal(AddEquipmentFormViewModel form)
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

                return Json(ApiResponseFactory.OperationFailure(firstError ?? "請確認設備資料是否填寫正確"));
            }

            try
            {
                var equipment = new Equipment
                {
                    equipmentName = form.EquipmentName,
                    EquipmentCategory = form.EquipmentCategory,
                    MaxUsers = form.MaxUsers,
                    AvailableTime = form.AvailableTime,
                    OpenTime = form.OpenTime,
                    CloseTime = form.CloseTime
                };

                _equipmentService.CreateEquipment(equipment);
                return Json(ApiResponseFactory.OperationSuccess("新增設備成功"));
            }
            catch (BusinessRuleException ex)
            {
                return Json(ApiResponseFactory.OperationFailure(ex.Message));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "透過彈窗新增設備時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure("新增設備失敗，請稍後再試"));
            }
        }

        // 設備新增這裡改成走 EquipmentService，
        // 代表 Controller 已經不直接碰資料層。
        [HttpPost]
        public IActionResult addEquipment(AddEquipmentFormViewModel form)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            if (!ModelState.IsValid)
            {
                form.ErrorMessage = "請確認設備資料是否填寫正確";
                return View(form);
            }

            try
            {
                var equipment = new Equipment
                {
                    equipmentName = form.EquipmentName,
                    EquipmentCategory = form.EquipmentCategory,
                    MaxUsers = form.MaxUsers,
                    AvailableTime = form.AvailableTime,
                    OpenTime = form.OpenTime,
                    CloseTime = form.CloseTime
                };

                _equipmentService.CreateEquipment(equipment);
            }
            catch (BusinessRuleException ex)
            {
                form.ErrorMessage = ex.Message;
                return View(form);
            }
            catch (Exception ex)
            {
                // 畫面只顯示簡短訊息，完整錯誤寫進 log 方便追查（和上面 JSON 版本一致）。
                _logger.LogError(ex, "新增設備（表單）時發生錯誤");
                form.ErrorMessage = "新增設備失敗";
                return View(form);
            }

            return RedirectToAction("Index");
        }

        [HttpPost]
        public IActionResult deleteEquipment(DeleteEquipmentFormViewModel form)
        {
            var accessRedirect = EnsureManagerRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            if (!ModelState.IsValid)
            {
                TempData["Error"] = "刪除設備失敗：缺少設備編號";
                return RedirectToAction("Index");
            }

            // 結果訊息放進 TempData，轉回設備清單頁後顯示（見 Views/Equipment/Index.cshtml）。
            try
            {
                var result = _equipmentService.DeleteEquipment(form.Id);
                TempData[result.Success ? "Success" : "Error"] = result.Message;
            }
            catch (Exception ex)
            {
                // 例如檢查完到刪除之間剛好有人預約，外鍵擋下刪除；記 log，畫面只顯示一般訊息。
                _logger.LogError(ex, "刪除設備 {EquipmentId} 失敗", form.Id);
                TempData["Error"] = "刪除設備失敗，請稍後再試。";
            }

            return RedirectToAction("Index");
        }

        [HttpPost]
        public IActionResult UpdateEquipment(UpdateEquipmentFormViewModel form)
        {
            if (EnsureManagerRedirect() != null)
            {
                return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
            }

            if (!ModelState.IsValid)
            {
                // 這裡多做一層後備解析，原因是設備管理頁是行內編輯，
                // 使用者有時只改一個欄位，但舊資料列的其他值可能不完全符合新的驗證規則。
                // 如果直接用 ModelState 擋掉，前端看起來會像是「設備種類改不了」。
                if (!TryBuildEquipmentFromRequest(out var fallbackEquipment, out var fallbackError))
                {
                    var firstError = ModelState.Values
                        .SelectMany(v => v.Errors)
                        .Select(e => e.ErrorMessage)
                        .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message));

                    return Json(ApiResponseFactory.OperationFailure(
                        fallbackError ?? firstError ?? "請確認設備欄位是否填寫正確"));
                }

                try
                {
                    _equipmentService.UpdateEquipment(fallbackEquipment);
                    return Json(ApiResponseFactory.OperationSuccess("更新設備成功"));
                }
                catch (BusinessRuleException ex)
                {
                    return Json(ApiResponseFactory.OperationFailure(ex.Message));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "使用後備解析更新設備 {EquipmentId} 時發生錯誤", fallbackEquipment.Id);
                    return Json(ApiResponseFactory.OperationFailure("更新設備時發生錯誤，請稍後再試"));
                }
            }

            try
            {
                var equipment = new Equipment
                {
                    Id = form.Id,
                    equipmentName = form.EquipmentName,
                    EquipmentCategory = form.EquipmentCategory,
                    MaxUsers = form.MaxUsers,
                    AvailableTime = form.AvailableTime,
                    OpenTime = form.OpenTime,
                    CloseTime = form.CloseTime
                };

                _equipmentService.UpdateEquipment(equipment);
                return Json(ApiResponseFactory.OperationSuccess("更新設備成功"));
            }
            catch (BusinessRuleException ex)
            {
                return Json(ApiResponseFactory.OperationFailure(ex.Message));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "更新設備 {EquipmentId} 時發生錯誤", form.Id);
                return Json(ApiResponseFactory.OperationFailure("更新設備時發生錯誤，請稍後再試"));
            }
        }

        private bool TryBuildEquipmentFromRequest(out Equipment equipment, out string? errorMessage)
        {
            equipment = new Equipment();
            errorMessage = null;

            var idValue = Request.Form["Id"].ToString();
            if (!byte.TryParse(idValue, out var equipmentId))
            {
                errorMessage = "設備編號格式錯誤";
                return false;
            }

            var equipmentName = Request.Form["EquipmentName"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(equipmentName))
            {
                errorMessage = "請輸入設備名稱";
                return false;
            }

            var equipmentCategory = Request.Form["EquipmentCategory"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(equipmentCategory))
            {
                errorMessage = "請選擇設備種類";
                return false;
            }

            if (equipmentCategory != "場館" && equipmentCategory != "場地" && equipmentCategory != "其他")
            {
                errorMessage = "設備種類僅支援場館、場地或其他";
                return false;
            }

            var maxUsersValue = Request.Form["MaxUsers"].ToString();
            if (!byte.TryParse(maxUsersValue, out var maxUsers) || maxUsers == 0)
            {
                errorMessage = "同時上限人數必須介於 1 到 255";
                return false;
            }

            var availableTimeValue = Request.Form["AvailableTime"].ToString();
            if (!short.TryParse(availableTimeValue, out var availableTime) || availableTime < 1 || availableTime > 1440)
            {
                errorMessage = "可使用時間必須介於 1 到 1440 分鐘";
                return false;
            }

            var openTimeValue = Request.Form["OpenTime"].ToString();
            if (!TimeSpan.TryParse(openTimeValue, out var openTime))
            {
                errorMessage = "開放時間格式錯誤";
                return false;
            }

            var closeTimeValue = Request.Form["CloseTime"].ToString();
            if (!TimeSpan.TryParse(closeTimeValue, out var closeTime))
            {
                errorMessage = "關閉時間格式錯誤";
                return false;
            }

            if (openTime >= closeTime)
            {
                errorMessage = "開放時間必須早於關閉時間";
                return false;
            }

            equipment = new Equipment
            {
                Id = equipmentId,
                equipmentName = equipmentName,
                EquipmentCategory = equipmentCategory,
                MaxUsers = maxUsers,
                AvailableTime = availableTime,
                OpenTime = openTime,
                CloseTime = closeTime
            };

            return true;
        }

        // 預約按鈕按下後，Controller 只做三件事：
        // 1. 取得目前使用者
        // 2. 呼叫 Service
        // 3. 把結果回給前端
        [HttpPost]
        public JsonResult MakeReservation(byte equipmentId)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsAuthenticated)
                {
                    return Json(new ReservationResult
                    {
                        Success = false,
                        Message = "請先登入系統"
                    });
                }

                var result = _reservationService.MakeReservation(equipmentId, currentUser);
                return Json(result);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "處理設備預約時發生未預期錯誤");
                return Json(new ReservationResult
                {
                    Success = false,
                    Message = ApiExceptionTranslator.ToUserMessage(e)
                });
            }
        }

        // 這個入口專門處理未來時段預約。
        // 和立即預約分開後，之後要補排隊轉換規則會比較安全。
        [HttpPost]
        public JsonResult CreateFutureReservation(FutureReservationRequestViewModel form)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsAuthenticated)
                {
                    return Json(new ReservationResult
                    {
                        Success = false,
                        Message = "請先登入系統"
                    });
                }

                var result = _reservationService.CreateFutureReservation(form, currentUser);
                return Json(result);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "建立未來時段預約時發生未預期錯誤");
                return Json(new ReservationResult
                {
                    Success = false,
                    Message = ApiExceptionTranslator.ToUserMessage(e)
                });
            }
        }

        [HttpPost]
        public JsonResult CancelReservation(int reservationId)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsAuthenticated)
                {
                    return Json(ApiResponseFactory.OperationFailure("請先登入系統"));
                }

                var success = _reservationService.CancelReservation(reservationId, currentUser);
                return Json(success
                    ? ApiResponseFactory.OperationSuccess("取消成功")
                    : ApiResponseFactory.OperationFailure("取消失敗"));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "取消預約時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure(ApiExceptionTranslator.ToUserMessage(e)));
            }
        }

        [HttpPost]
        public JsonResult EndUsage(int reservationId)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsAuthenticated)
                {
                    return Json(ApiResponseFactory.OperationFailure("請先登入"));
                }

                var success = _reservationService.EndUsage(reservationId, currentUser);
                return Json(success
                    ? ApiResponseFactory.OperationSuccess("結束使用成功")
                    : ApiResponseFactory.OperationFailure("結束使用失敗，請檢查預約狀態"));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "結束設備使用時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure("結束使用失敗: " + ApiExceptionTranslator.ToUserMessage(e, e.Message)));
            }
        }

        [HttpPost]
        public JsonResult ForceEndUsage(int reservationId)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsManager)
                {
                    return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
                }

                var success = _reservationService.ForceEndUsage(reservationId, currentUser);
                return Json(success
                    ? ApiResponseFactory.OperationSuccess("已由管理者強制結束使用")
                    : ApiResponseFactory.OperationFailure("強制結束失敗，請確認該預約是否仍在使用中"));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "管理者強制結束使用時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure(ApiExceptionTranslator.ToUserMessage(e, e.Message)));
            }
        }

        [HttpPost]
        public JsonResult ForceCancelScheduledReservation(int reservationId)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsManager)
                {
                    return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
                }

                var success = _reservationService.ForceCancelScheduledReservation(reservationId, currentUser);
                return Json(success
                    ? ApiResponseFactory.OperationSuccess("已由管理者取消未來預約")
                    : ApiResponseFactory.OperationFailure("取消失敗，請確認該預約是否尚未開始"));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "管理者取消未來預約時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure(ApiExceptionTranslator.ToUserMessage(e, e.Message)));
            }
        }

        [HttpPost]
        public JsonResult ForceRescheduleScheduledReservation(AdminRescheduleReservationFormViewModel form)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsManager)
                {
                    return Json(new ReservationResult
                    {
                        Success = false,
                        Message = "您沒有管理員權限"
                    });
                }

                if (!ModelState.IsValid)
                {
                    return Json(new ReservationResult
                    {
                        Success = false,
                        Message = "請確認新的日期與時段是否填寫完整"
                    });
                }

                var result = _reservationService.ForceRescheduleScheduledReservation(form, currentUser);
                return Json(result);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "管理者調整未來預約時段時發生錯誤");
                return Json(new ReservationResult
                {
                    Success = false,
                    Message = ApiExceptionTranslator.ToUserMessage(e, e.Message)
                });
            }
        }

        [HttpGet]
        public JsonResult PreviewRescheduleScheduledReservation(
            int reservationId,
            string reservationDate,
            string selectedSlotStartTime)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsManager)
                {
                    return Json(ApiResponseFactory.DataFailure<ReservationAdjustmentPreviewResponse>("您沒有管理員權限"));
                }

                var preview = _reservationService.PreviewRescheduleScheduledReservation(
                    new AdminRescheduleReservationFormViewModel
                    {
                        ReservationId = reservationId,
                        ReservationDate = reservationDate,
                        SelectedSlotStartTime = selectedSlotStartTime
                    },
                    currentUser);

                return Json(ApiResponseFactory.DataSuccess(preview));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "預覽管理者調整未來預約時段影響時發生錯誤");
                return Json(ApiResponseFactory.DataFailure<ReservationAdjustmentPreviewResponse>(
                    ApiExceptionTranslator.ToUserMessage(e, e.Message)));
            }
        }

        [HttpPost]
        public JsonResult ProcessAllQueues()
        {
            try
            {
                if (!_currentUserService.IsManager())
                {
                    return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
                }

                _queueService.ProcessAllQueues();
                return Json(ApiResponseFactory.OperationSuccess("已處理所有排隊隊列"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "處理所有排隊隊列時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure(ApiExceptionTranslator.ToUserMessage(ex, ex.Message)));
            }
        }

        [HttpPost]
        public JsonResult ProcessEquipmentQueue(byte equipmentId)
        {
            try
            {
                if (!_currentUserService.IsManager())
                {
                    return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
                }

                _queueService.ProcessEquipmentQueue(equipmentId);
                return Json(ApiResponseFactory.OperationSuccess("已處理設備排隊隊列"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "處理設備 {EquipmentId} 排隊隊列時發生錯誤", equipmentId);
                return Json(ApiResponseFactory.OperationFailure(ApiExceptionTranslator.ToUserMessage(ex, ex.Message)));
            }
        }

        [HttpGet]
        public JsonResult GetQueueDebugInfo(byte equipmentId)
        {
            try
            {
                if (!_currentUserService.IsManager())
                {
                    return Json(ApiResponseFactory.DataFailure<QueueDebugInfoResponse>("您沒有管理員權限"));
                }

                var debugInfo = _queueService.GetQueueDebugInfo(equipmentId);
                return Json(ApiResponseFactory.DataSuccess(debugInfo));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "取得設備 {EquipmentId} 排隊偵錯資訊時發生錯誤", equipmentId);
                return Json(ApiResponseFactory.DataFailure<QueueDebugInfoResponse>(ApiExceptionTranslator.ToUserMessage(ex)));
            }
        }

        [HttpGet]
        public IActionResult CheckAvailability(byte equipmentId)
        {
            try
            {
                var result = _equipmentService.CheckAvailability(equipmentId);
                return Json(ApiResponseFactory.DataSuccess(new AvailabilitySummaryResponse
                {
                    IsAvailable = result.IsAvailable,
                    Message = result.Message
                }));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "檢查設備 {EquipmentId} 可用性時發生錯誤", equipmentId);
                return Json(ApiResponseFactory.DataFailure(
                    "檢查失敗: " + ApiExceptionTranslator.ToUserMessage(e, e.Message),
                    new AvailabilitySummaryResponse
                    {
                        IsAvailable = false,
                        Message = "檢查失敗: " + ApiExceptionTranslator.ToUserMessage(e, e.Message)
                    }));
            }
        }

        [HttpGet]
        public JsonResult GetQueueInfo(byte equipmentId)
        {
            try
            {
                var queueInfo = _queueService.GetQueueInfo(equipmentId);
                return Json(ApiResponseFactory.DataSuccess(queueInfo));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "取得設備 {EquipmentId} 排隊資訊時發生錯誤", equipmentId);
                return Json(ApiResponseFactory.DataFailure<QueueInfoResponse>(ApiExceptionTranslator.ToUserMessage(e, "取得排隊資訊失敗，請稍後再試。")));
            }
        }

        [HttpGet]
        public JsonResult GetCurrentUser()
        {
            var currentUser = _currentUserService.GetCurrentUser();
            if (!currentUser.IsAuthenticated)
            {
                return Json(new CurrentUserResponse
                {
                    IsLoggedIn = false
                });
            }

            return Json(new CurrentUserResponse
            {
                IsLoggedIn = true,
                UserId = currentUser.UserId,
                UserName = currentUser.UserName,
                Role = currentUser.Role,
                IsManager = currentUser.IsManager
            });
        }

        public IActionResult Reservation()
        {
            var accessRedirect = EnsureAuthenticatedRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var currentUser = GetCurrentUserInfo();

            var viewModel = new EquipmentReservationPageViewModel
            {
                Equipments = _equipmentService.GetAllEquipments(),
                SlotIntervalMinutes = _futureReservationPlanningService.GetSlotIntervalMinutes(),
                AdvanceReservationDays = _futureReservationPlanningService.GetAdvanceReservationDays(),
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            };

            return View(viewModel);
        }

        // 第二階段的未來預約先從這個規劃入口開始。
        // 建立流程會另外走 CreateFutureReservation，避免查詢和寫入混在一起。
        [HttpGet]
        public JsonResult GetFutureReservationPlanning(byte equipmentId, string? reservationDate)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsAuthenticated)
                {
                    return Json(ApiResponseFactory.DataFailure<FutureReservationPlanningResponse>("請先登入"));
                }

                DateOnly? parsedDate = null;
                if (!string.IsNullOrWhiteSpace(reservationDate)
                    && DateOnly.TryParse(reservationDate, out var date))
                {
                    parsedDate = date;
                }

                var planning = _futureReservationPlanningService.BuildPlanning(equipmentId, parsedDate);
                return Json(ApiResponseFactory.DataSuccess(planning));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "取得設備 {EquipmentId} 未來預約規劃時發生錯誤", equipmentId);
                return Json(ApiResponseFactory.DataFailure<FutureReservationPlanningResponse>(
                    ApiExceptionTranslator.ToUserMessage(e, e.Message)));
            }
        }

        public IActionResult MyReservations()
        {
            var accessRedirect = EnsureAuthenticatedRedirect();
            if (accessRedirect != null)
            {
                return accessRedirect;
            }

            var currentUser = GetCurrentUserInfo();
            return View(new MyReservationsPageViewModel
            {
                CurrentUserName = currentUser.UserName,
                IsManager = currentUser.IsManager
            });
        }

        // 「我的預約」頁面的主要資料來源。
        // Controller 不直接查資料庫，而是交給 Service 整理成前端需要的格式。
        [HttpGet]
        public JsonResult GetMyReservations()
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsAuthenticated)
                {
                    return Json(ApiResponseFactory.DataFailure<UserReservationsResponse>("請先登入"));
                }

                var result = _reservationService.GetUserReservations(currentUser);
                return Json(ApiResponseFactory.DataSuccess(result));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "取得目前使用者預約資料時發生錯誤");
                return Json(ApiResponseFactory.DataFailure<UserReservationsResponse>(ApiExceptionTranslator.ToUserMessage(e)));
            }
        }

        [HttpGet]
        public JsonResult TestDataFormat()
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsManager)
                {
                    return Json(ApiResponseFactory.Error("您沒有管理員權限"));
                }

                var reservations = _reservationService.GetUserReservations(currentUser);

                return Json(new ReservationDataFormatResponse
                {
                    ActiveReservationsCount = reservations.ActiveReservations.Count,
                    WaitingReservationsCount = reservations.WaitingReservations.Count,
                    HistoryReservationsCount = reservations.HistoryReservations.Count,
                    SampleActive = reservations.ActiveReservations.FirstOrDefault(),
                    SampleWaiting = reservations.WaitingReservations.FirstOrDefault(),
                    SampleHistory = reservations.HistoryReservations.FirstOrDefault(),
                    DataTypes = new ReservationDataTypesInfo
                    {
                        ActiveType = reservations.ActiveReservations.GetType().Name,
                        WaitingType = reservations.WaitingReservations.GetType().Name,
                        HistoryType = reservations.HistoryReservations.GetType().Name
                    }
                });
            }
            catch (Exception e)
            {
                _logger.LogError(e, "測試預約資料格式時發生錯誤");
                // 不回傳 StackTrace：堆疊內容會暴露程式路徑與內部結構，細節已寫進上面的 log。
                return Json(ApiResponseFactory.Error(ApiExceptionTranslator.ToUserMessage(e)));
            }
        }

        [HttpGet]
        public JsonResult CheckEquipmentAvailability(byte equipmentId)
        {
            try
            {
                var availability = _reservationService.CheckEquipmentAvailability(equipmentId);
                return Json(ApiResponseFactory.DataSuccess(availability));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "檢查設備 {EquipmentId} 預約可用性時發生錯誤", equipmentId);
                var userMessage = ApiExceptionTranslator.ToUserMessage(e, e.Message);
                return Json(ApiResponseFactory.DataFailure(
                    "檢查失敗: " + userMessage,
                    new EquipmentAvailabilityResponse
                    {
                        IsAvailable = false,
                        CanReserve = false,
                        IsFull = false,
                        Message = "檢查失敗: " + userMessage,
                        ServerTaiwanTime = _clock.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    }));
            }
        }

        [HttpPost]
        public JsonResult ManualCleanExpiredReservations()
        {
            try
            {
                if (!_currentUserService.IsManager())
                {
                    return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
                }

                _reservationService.AutoCompleteExpiredReservations();
                return Json(ApiResponseFactory.OperationSuccess("已手動清理過期預約"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "手動清理過期預約時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure($"清理失敗: {ApiExceptionTranslator.ToUserMessage(ex, ex.Message)}"));
            }
        }

        [HttpPost]
        public JsonResult CancelQueue(int queueId)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsAuthenticated)
                {
                    return Json(ApiResponseFactory.OperationFailure("請先登入"));
                }

                var success = _queueService.CancelQueue(queueId, currentUser);
                return Json(success
                    ? ApiResponseFactory.OperationSuccess("取消排隊成功")
                    : ApiResponseFactory.OperationFailure("取消排隊失敗"));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "取消排隊時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure("取消排隊失敗: " + ApiExceptionTranslator.ToUserMessage(e, e.Message)));
            }
        }

        [HttpPost]
        public JsonResult ForceCancelQueue(int queueId)
        {
            try
            {
                var currentUser = _currentUserService.GetCurrentUser();
                if (!currentUser.IsManager)
                {
                    return Json(ApiResponseFactory.OperationFailure("您沒有管理員權限"));
                }

                var success = _queueService.ForceCancelQueue(queueId, currentUser);
                return Json(success
                    ? ApiResponseFactory.OperationSuccess("已由管理者移除排隊紀錄")
                    : ApiResponseFactory.OperationFailure("移除排隊失敗，請確認該紀錄是否仍存在"));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "管理者移除排隊時發生錯誤");
                return Json(ApiResponseFactory.OperationFailure(ApiExceptionTranslator.ToUserMessage(e, e.Message)));
            }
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
