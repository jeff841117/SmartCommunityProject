using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    // Repository 層的工作很單純：專心跟資料庫溝通。
    // 這樣 Service 不需要知道 SQL 長什麼樣子，分工會更清楚。
    public class ReservationRepository
    {
        // ── 查詢用的共用 SELECT（已改用 Dapper，依「欄位名稱 = 屬性名稱」自動填入物件）──
        // 型別說明：AvailableTime 欄位是 smallint，DTO 屬性是 int，所以在 SQL 先 CAST 成 INT，對應更直接。

        // 使用中清單（會員自己的、後台全部的共用）。
        private const string ActiveReservationSelectSql = @"
                SELECT r.Id,
                       r.EquipmentId,
                       e.equipmentName AS EquipmentName,
                       r.UserId,
                       r.StartTime,
                       CAST(e.AvailableTime AS INT) AS AvailableTime,
                       r.ReservationTime,
                       r.Status
                FROM Reservations r
                INNER JOIN Equipment e ON r.EquipmentId = e.Id";

        // 未來預約清單（會員自己的、後台全部的共用）；先讀成 ScheduledReservationRow，再補上風險估算。
        private const string ScheduledReservationSelectSql = @"
                SELECT r.Id,
                       r.EquipmentId,
                       e.equipmentName AS EquipmentName,
                       r.UserId,
                       r.ReservationTime,
                       r.ReservedStartTime,
                       r.ReservedEndTime,
                       r.DurationMinutes,
                       r.Status
                FROM Reservations r
                INNER JOIN Equipment e ON r.EquipmentId = e.Id";

        // 排隊清單（會員自己的、後台全部的共用）；QueueType 舊資料為 NULL 時視為 1（一般排隊）。
        private const string WaitingReservationSelectSql = @"
                SELECT wq.Id,
                       wq.EquipmentId,
                       e.equipmentName AS EquipmentName,
                       wq.UserId,
                       wq.QueueTime,
                       wq.Position,
                       CAST(e.AvailableTime AS INT) AS AverageUsageTime,
                       ISNULL(wq.QueueType, 1) AS QueueType
                FROM WaitingQueue wq
                INNER JOIN Equipment e ON wq.EquipmentId = e.Id";

        private readonly DBmanager _dbManager;
        private readonly EquipmentStateNotifier _equipmentStateNotifier;
        private readonly QueueProcessingCoordinator _queueProcessingCoordinator;

        private readonly TaiwanClock _clock;

        // 錯誤紀錄：以前用 Console.WriteLine，沒有等級也沒有例外的堆疊，正式站很難篩出來。
        // 改用 ILogger 後，錯誤會以 fail 等級寫進 pm2 的 log，並附上完整例外。
        // 網站由 DI 自動注入；測試手動 new 時沒給就用 NullLogger（不輸出）。
        private readonly ILogger<ReservationRepository> _logger;

        public ReservationRepository(
            DBmanager dbManager,
            EquipmentStateNotifier equipmentStateNotifier,
            QueueProcessingCoordinator queueProcessingCoordinator,
            TaiwanClock? clock = null,
            ILogger<ReservationRepository>? logger = null)
        {
            _clock = clock ?? TaiwanClock.System;   // 台灣時間來源（見 Services/TaiwanClock.cs）
            _logger = logger ?? NullLogger<ReservationRepository>.Instance;
            _dbManager = dbManager;
            _equipmentStateNotifier = equipmentStateNotifier;
            _queueProcessingCoordinator = queueProcessingCoordinator;
        }

        // 這一輪把建立預約的主要判斷搬進 Repository。
        // 新手可以把它理解成：
        // 1. 先確認設備與使用者狀態
        // 2. 再決定是直接開始使用，還是加入排隊
        public ReservationResult CreateReservation(byte equipmentId, string userKey)
        {
            try
            {
                var equipment = GetEquipmentById(equipmentId);
                if (equipment == null)
                {
                    return new ReservationResult { Success = false, Message = "設備不存在" };
                }

                // 從這裡開始到寫入完成，同一台設備一次只允許一個請求執行。
                // 否則兩個請求會同時看到「還有空位」或「這個人還沒預約」，造成超賣或重複預約。
                using var equipmentLock = EquipmentLock.Acquire(_dbManager, equipmentId);

                var taiwanTime = _clock.Now;

                // 先擋掉重複預約，避免同一個人反覆建立相同設備的使用中資料。
                if (HasActiveReservationForSameEquipment(equipmentId, userKey))
                {
                    return new ReservationResult
                    {
                        Success = false,
                        Message = "您在此設備已有進行中的預約，無法重複預約"
                    };
                }

                // 如果已經在排隊，就不應該再加一次相同設備的排隊資料。
                if (IsUserInWaitingQueue(equipmentId, userKey))
                {
                    return new ReservationResult
                    {
                        Success = false,
                        Message = "您已在此設備的排隊隊伍中，請耐心等候"
                    };
                }

                if (!IsWithinOperatingHours(equipment, taiwanTime))
                {
                    return new ReservationResult { Success = false, Message = "不在設備開放時間內" };
                }

                // 「現在開始用一次」還有沒有名額：和排隊補位用同一個算法（RepositorySqlHelper.GetAvailableSlotsNow），
                // 已扣掉接下來這段使用時間內被未來預約保留的名額。
                // 名額不夠時改走排隊，而不是侵占預約者的時段。
                //
                // 已經有人在排隊時，就算算出來有名額也一律排隊，不可以插隊：
                // 結束使用、取消使用中會先改狀態、再去拿設備鎖補位，兩步之間若剛好有人立即預約，
                // 會看到「空出來的名額」而直接開始用，排第一位的人反而補不上。
                // 正常情況下有名額時排隊早就被補完了，所以「有名額又有人排隊」只會出現在這個空檔。
                int currentUsers;
                int availableSlots;
                int waitingCount;
                using (var slotConnection = _dbManager.CreateConnection())
                {
                    slotConnection.Open();
                    currentUsers = RepositorySqlHelper.GetCurrentUsers(slotConnection, equipmentId);
                    availableSlots = RepositorySqlHelper.GetAvailableSlotsNow(slotConnection, equipment, taiwanTime);
                    waitingCount = slotConnection.ExecuteScalar<int>(
                        "SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId",
                        new { EquipmentId = equipmentId });
                }

                if (availableSlots > 0 && waitingCount == 0)
                {
                    // 還有名額時，直接建立使用中的預約。
                    var reservation = new Reservation
                    {
                        EquipmentId = equipmentId,
                        UserId = userKey,
                        StartTime = taiwanTime,
                        ReservationTime = taiwanTime,
                        Status = ReservationStatus.InProgress
                    };

                    InsertReservation(reservation);

                    return new ReservationResult
                    {
                        Success = true,
                        Message = "預約成功，立即開始使用"
                    };
                }

                // 不能直接開始時，就改成加入排隊並回傳預估等待資訊。
                // 這裡包含三種情況：
                // 1. 設備當下已滿
                // 2. 雖然當下有空位，但後面已有未來預約先保留了容量
                // 3. 有空位但已經有人在排隊（名額剛空出、補位還沒做完的空檔）
                var queuePosition = AddToWaitingQueue(equipmentId, userKey);
                var estimatedWaitTime = CalculateEstimatedWaitTime(equipment, queuePosition, taiwanTime);

                string queuedMessage;
                if (availableSlots > 0)
                {
                    queuedMessage = "目前已有其他人在排隊，已依順序加入排隊";
                }
                else if (currentUsers < equipment.MaxUsers)
                {
                    queuedMessage = "此設備後續時段已有未來預約保留名額，已改為加入排隊";
                }
                else
                {
                    queuedMessage = "設備已滿，已加入排隊";
                }

                return new ReservationResult
                {
                    Success = true,
                    Message = queuedMessage,
                    WaitingPosition = queuePosition,
                    EstimatedWaitTime = estimatedWaitTime,
                    ExpectedStartTime = taiwanTime.AddMinutes(estimatedWaitTime)
                };
            }
            catch (EquipmentBusyException ex)
            {
                // 等不到設備鎖：訊息是我們自己寫的中文，可以直接顯示。
                return new ReservationResult { Success = false, Message = ex.Message };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "建立預約時發生錯誤（設備 {EquipmentId}）", equipmentId);
                return new ReservationResult { Success = false, Message = "系統錯誤，請稍後再試" };
            }
        }

        // 第二階段真正開始落地「未來時段預約」。
        // 這裡會建立一筆 Scheduled 預約，而不是立即開始使用。
        public ReservationResult CreateScheduledReservation(FutureReservationRequestViewModel request, string userKey)
        {
            try
            {
                var equipment = GetEquipmentById(request.EquipmentId);
                if (equipment == null)
                {
                    return new ReservationResult { Success = false, Message = "設備不存在" };
                }

                if (!DateOnly.TryParse(request.ReservationDate, out var reservationDate))
                {
                    return new ReservationResult { Success = false, Message = "預約日期格式不正確" };
                }

                if (!TimeOnly.TryParse(request.SelectedSlotStartTime, out var slotStartTime))
                {
                    return new ReservationResult { Success = false, Message = "預約時段格式不正確" };
                }

                // 未來預約一樣是「先推算容量、再寫入」，同一台設備要排隊執行，避免兩人同時訂走最後一個名額。
                using var equipmentLock = EquipmentLock.Acquire(_dbManager, request.EquipmentId);

                var taiwanTime = _clock.Now;
                var reservedStartTime = reservationDate.ToDateTime(slotStartTime);
                var reservedEndTime = reservedStartTime.AddMinutes(equipment.AvailableTime);
                var latestStartTime = reservationDate.ToDateTime(TimeOnly.MinValue).Add(equipment.CloseTime).AddMinutes(-equipment.AvailableTime);

                if (reservedStartTime <= taiwanTime)
                {
                    return new ReservationResult { Success = false, Message = "該時段已過期，請刷新頁面" };
                }

                if (reservedStartTime.TimeOfDay < equipment.OpenTime || reservedStartTime > latestStartTime)
                {
                    return new ReservationResult { Success = false, Message = "選擇的時段不在設備可預約範圍內" };
                }

                if (HasAnyInProgressReservation(userKey))
                {
                    return new ReservationResult
                    {
                        Success = false,
                        Message = "您目前已有進行中的預約，請先結束使用後再建立未來預約"
                    };
                }

                if (HasScheduledReservationConflict(userKey, reservedStartTime, reservedEndTime))
                {
                    return new ReservationResult
                    {
                        Success = false,
                        Message = "您在這個時段已有其他預約，請改選其他時間"
                    };
                }

                var forecast = BuildFutureReservationForecast(equipment, reservedStartTime, reservedEndTime);
                if (forecast.HasReservedCapacityConflict)
                {
                    return new ReservationResult
                    {
                        Success = false,
                        Message = forecast.Message
                    };
                }

                if (forecast.QueueExpected && !request.ConfirmQueueExpected)
                {
                    return new ReservationResult
                    {
                        Success = false,
                        RequiresConfirmation = true,
                        QueueExpected = true,
                        Message = forecast.Message,
                        ScheduledStartTime = reservedStartTime,
                        ScheduledEndTime = reservedEndTime
                    };
                }

                using var connection = _dbManager.CreateConnection();
                connection.Execute(@"
                    INSERT INTO Reservations
                    (
                        EquipmentId,
                        UserId,
                        StartTime,
                        EndTime,
                        ReservationTime,
                        Status,
                        CreatedAt,
                        ReservedStartTime,
                        ReservedEndTime,
                        DurationMinutes,
                        ReservationType
                    )
                    VALUES
                    (
                        @EquipmentId,
                        @UserId,
                        @StartTime,
                        @EndTime,
                        @ReservationTime,
                        @Status,
                        @CreatedAt,
                        @ReservedStartTime,
                        @ReservedEndTime,
                        @DurationMinutes,
                        @ReservationType
                    )",
                    new
                    {
                        EquipmentId = request.EquipmentId,
                        UserId = userKey,
                        StartTime = reservedStartTime,
                        EndTime = (DateTime?)null, // 未來預約還沒結束，存 NULL
                        ReservationTime = taiwanTime,
                        Status = (int)(forecast.QueueExpected
                            ? ReservationStatus.ScheduledQueueExpected
                            : ReservationStatus.Scheduled),
                        CreatedAt = taiwanTime,
                        ReservedStartTime = reservedStartTime,
                        ReservedEndTime = reservedEndTime,
                        DurationMinutes = (int)equipment.AvailableTime,
                        ReservationType = forecast.QueueExpected ? 3 : 2 // 2 = 未來預約、3 = 未來預約（預估需排隊）
                    });

                return new ReservationResult
                {
                    Success = true,
                    Message = forecast.QueueExpected
                        ? "未來時段預約已建立，但依目前推算到時仍可能需要排隊，系統會到點時自動併入排隊尾端"
                        : "未來時段預約成功",
                    QueueExpected = forecast.QueueExpected,
                    ScheduledStartTime = reservedStartTime,
                    ScheduledEndTime = reservedEndTime
                };
            }
            catch (EquipmentBusyException ex)
            {
                return new ReservationResult { Success = false, Message = ex.Message };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "建立未來時段預約時發生錯誤");
                return new ReservationResult { Success = false, Message = "建立未來預約失敗，請稍後再試" };
            }
        }

        // 取消預約這一輪已經正式搬到 Repository。
        // 流程是：
        // 1. 先確認這筆預約存在且屬於該使用者
        // 2. 更新狀態為 Cancelled
        // 3. 如果原本是使用中，再通知設備狀態變化
        public bool CancelReservation(int reservationId, string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open(); // 查狀態與更新共用同一條連線

            var statusValue = connection.ExecuteScalar<int?>(
                "SELECT Status FROM Reservations WHERE Id = @Id AND UserId = @UserId",
                new { Id = reservationId, UserId = userKey });
            if (statusValue == null)
            {
                return false;
            }

            var currentStatus = (ReservationStatus)statusValue.Value;

            // 哪些狀態可以取消，統一照 ReservationStatusRules（那裡有完整的狀態流轉表）：
            // - 已預約、預約但預估要排隊、使用中：直接改成已取消；
            // - 排隊中（預約到點轉排隊）：改走取消排隊流程，排隊紀錄、順位、原預約一起處理；
            // - 已完成、已取消：不能再取消，否則歷史紀錄會被改掉。
            if (ReservationStatusRules.CancelGoesThroughQueue(currentStatus))
            {
                return _queueProcessingCoordinator.CancelQueueOfReservation(reservationId, userKey);
            }

            if (!ReservationStatusRules.CanCancelDirectly(currentStatus))
            {
                return false;
            }

            // UPDATE 加上「狀態仍是剛才讀到的狀態」：
            // 讀取和更新之間，背景服務可能已把未來預約轉成使用中。沒有這個條件，
            // 會把使用中的紀錄改成已取消，卻因為 currentStatus 是舊值而不觸發補位，人數算錯。
            // 狀態已變時影響 0 筆、回傳 false，使用者重新整理後再取消即可。
            var rowsAffected = connection.Execute(
                "UPDATE Reservations SET Status = @Status, EndTime = @EndTime WHERE Id = @Id AND Status = @CurrentStatus",
                new
                {
                    Status = (int)ReservationStatus.Cancelled,
                    EndTime = _clock.Now,
                    Id = reservationId,
                    CurrentStatus = (int)currentStatus
                });
            if (rowsAffected <= 0)
            {
                return false;
            }

            // 取消後馬上試一次補位：
            // - 取消使用中：空出正在用的名額；
            // - 取消未來預約：補位會扣掉未來預約保留的名額，取消後保留的名額也空出來了。
            // 不在這裡補，排隊的人要等背景服務下一輪（最多 1 分鐘）才補上。
            var reservation = GetReservationById(reservationId);
            if (reservation != null)
            {
                _queueProcessingCoordinator.ProcessEquipmentQueue(reservation.EquipmentId);
            }

            return true;
        }

        // 結束使用的流程比取消預約多一步：
        // 成功更新成 Completed 後，要立即處理排隊遞補。
        public bool EndUsage(int reservationId, string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var result = connection.ExecuteScalar<byte?>(
                "SELECT EquipmentId FROM Reservations WHERE Id = @Id AND UserId = @UserId AND Status = @Status",
                new { Id = reservationId, UserId = userKey, Status = (int)ReservationStatus.InProgress });
            if (result == null)
            {
                return false;
            }

            var equipmentId = result.Value;

            var rowsAffected = connection.Execute(
                "UPDATE Reservations SET Status = @Status, EndTime = @EndTime WHERE Id = @Id",
                new { Status = (int)ReservationStatus.Completed, EndTime = _clock.Now, Id = reservationId });
            if (rowsAffected <= 0)
            {
                return false;
            }

            _queueProcessingCoordinator.ProcessEquipmentQueue(equipmentId);
            return true;
        }

        // 管理者強制結束使用時，不需要比對預約擁有者，
        // 但仍然只允許針對「使用中」的資料執行，避免誤傷其他狀態。
        public bool ForceEndUsage(int reservationId, int? managerUserId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var result = connection.ExecuteScalar<byte?>(
                "SELECT EquipmentId FROM Reservations WHERE Id = @Id AND Status = @Status",
                new { Id = reservationId, Status = (int)ReservationStatus.InProgress });
            if (result == null)
            {
                return false;
            }

            var equipmentId = result.Value;

            var endedAt = _clock.Now;
            var rowsAffected = connection.Execute(@"
                UPDATE Reservations
                SET Status = @Status,
                    EndTime = @EndTime,
                    ActualEndTime = @ActualEndTime,
                    EndedByType = @EndedByType,
                    EndedByUserId = @EndedByUserId
                WHERE Id = @Id",
                new
                {
                    Status = (int)ReservationStatus.Completed,
                    EndTime = endedAt,          // 兩個欄位用同一個時間點，避免差幾微秒
                    ActualEndTime = endedAt,
                    EndedByType = 2, // 2 = 管理者結束
                    EndedByUserId = managerUserId, // null 會存成資料庫的 NULL
                    Id = reservationId
                });
            if (rowsAffected <= 0)
            {
                return false;
            }

            _queueProcessingCoordinator.ProcessEquipmentQueue(equipmentId);
            return true;
        }

        // 管理者可直接取消尚未開始的未來預約。
        // 這裡只允許 Scheduled / ScheduledQueueExpected，
        // 避免把已在使用中或已完成的資料誤取消。
        public bool ForceCancelScheduledReservation(int reservationId, int? managerUserId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var scheduledStatuses = new
            {
                ScheduledStatus = (int)ReservationStatus.Scheduled,
                ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected
            };

            var result = connection.ExecuteScalar<byte?>(@"
                SELECT EquipmentId
                FROM Reservations
                WHERE Id = @Id
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)",
                new { Id = reservationId, scheduledStatuses.ScheduledStatus, scheduledStatuses.ScheduledQueueExpectedStatus });
            if (result == null)
            {
                return false;
            }

            // 更新時再檢查一次狀態：讀取之後背景服務可能已把它轉成使用中，
            // 這時不可以改成已取消，否則使用中人數少算、可能超賣。
            var cancelled = connection.Execute(@"
                UPDATE Reservations
                SET Status = @Status,
                    CancelledAt = @CancelledAt,
                    CancelReason = @CancelReason,
                    CancelledByUserId = @CancelledByUserId
                WHERE Id = @Id
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)",
                new
                {
                    scheduledStatuses.ScheduledStatus,
                    scheduledStatuses.ScheduledQueueExpectedStatus,
                    Status = (int)ReservationStatus.Cancelled,
                    CancelledAt = _clock.Now,
                    CancelReason = "管理者於後台取消未來預約",
                    CancelledByUserId = managerUserId, // null 會存成資料庫的 NULL
                    Id = reservationId
                }) > 0;

            // 保留的名額空出來了：馬上試一次補位（原因同 CancelReservation）。
            if (cancelled)
            {
                _queueProcessingCoordinator.ProcessEquipmentQueue(result.Value);
            }

            return cancelled;
        }

        // 管理者調整未來預約時段時，要重新套用一遍未來預約規則。
        // 這樣可以確保後台調整與前台建立走的是同一套保留名額與排隊推算邏輯。
        public ReservationResult RescheduleScheduledReservation(
            AdminRescheduleReservationFormViewModel request,
            int? managerUserId)
        {
            try
            {
                _ = managerUserId;

                // 調整時段也是「先推算容量、再寫入」，必須和建立未來預約共用設備鎖，
                // 否則兩個操作同時把最後一個名額分配出去，就會超賣。
                var lockEquipmentId = GetReservationEquipmentId(request.ReservationId);
                if (lockEquipmentId == null)
                {
                    return new ReservationResult { Success = false, Message = "找不到要調整的預約" };
                }

                using var equipmentLock = EquipmentLock.Acquire(_dbManager, lockEquipmentId.Value);

                var evaluation = EvaluateRescheduleScheduledReservation(request);
                if (!evaluation.CanProceed || evaluation.ExistingReservation == null)
                {
                    return new ReservationResult
                    {
                        Success = false,
                        Message = evaluation.Message
                    };
                }

                if (evaluation.Forecast!.QueueExpected && !request.ConfirmQueueExpected)
                {
                    return new ReservationResult
                    {
                        Success = false,
                        RequiresConfirmation = true,
                        QueueExpected = true,
                        Message = evaluation.Message,
                        ScheduledStartTime = evaluation.ReservedStartTime,
                        ScheduledEndTime = evaluation.ReservedEndTime
                    };
                }

                using var connection = _dbManager.CreateConnection();

                // 只允許調整「尚未開始」的未來預約：
                // 如果背景服務剛好把它轉成使用中，沒有這個條件會被改回未來預約並清掉實際開始時間。
                var updated = connection.Execute(@"
                    UPDATE Reservations
                    SET StartTime = @StartTime,
                        ReservedStartTime = @ReservedStartTime,
                        ReservedEndTime = @ReservedEndTime,
                        DurationMinutes = @DurationMinutes,
                        Status = @Status,
                        ReservationType = @ReservationType,
                        ActualStartTime = NULL,
                        EndTime = NULL,
                        ActualEndTime = NULL,
                        CancelledAt = NULL,
                        CancelReason = NULL,
                        CancelledByUserId = NULL,
                        EndedByType = NULL,
                        EndedByUserId = NULL
                    WHERE Id = @Id
                      AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)",
                    new
                    {
                        ScheduledStatus = (int)ReservationStatus.Scheduled,
                        ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected,
                        StartTime = evaluation.ReservedStartTime,
                        ReservedStartTime = evaluation.ReservedStartTime,
                        ReservedEndTime = evaluation.ReservedEndTime,
                        DurationMinutes = (int)evaluation.Equipment!.AvailableTime,
                        Status = (int)(evaluation.Forecast.QueueExpected
                            ? ReservationStatus.ScheduledQueueExpected
                            : ReservationStatus.Scheduled),
                        ReservationType = evaluation.Forecast.QueueExpected ? 3 : 2,
                        Id = evaluation.ExistingReservation.Id
                    });

                if (updated <= 0)
                {
                    return new ReservationResult
                    {
                        Success = false,
                        Message = "調整預約時段失敗，請稍後再試"
                    };
                }

                // 原本的時段不再保留：如果排隊的人是因為原時段的保留名額補不上，現在可以補了。
                // 設備鎖可重入（同一個執行緒），在鎖內呼叫補位不會卡住。
                _queueProcessingCoordinator.ProcessEquipmentQueue(lockEquipmentId.Value);

                return new ReservationResult
                {
                    Success = true,
                    Message = evaluation.Forecast.QueueExpected
                        ? "管理者已調整預約時段，但依目前推算到時仍可能需要排隊"
                        : "管理者已成功調整預約時段",
                    QueueExpected = evaluation.Forecast.QueueExpected,
                    ScheduledStartTime = evaluation.ReservedStartTime,
                    ScheduledEndTime = evaluation.ReservedEndTime
                };
            }
            catch (EquipmentBusyException ex)
            {
                return new ReservationResult { Success = false, Message = ex.Message };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "管理者調整未來預約時段時發生錯誤");
                return new ReservationResult
                {
                    Success = false,
                    Message = "調整預約時段失敗，請稍後再試"
                };
            }
        }

        public ReservationAdjustmentPreviewResponse PreviewRescheduleScheduledReservation(
            AdminRescheduleReservationFormViewModel request)
        {
            try
            {
                var evaluation = EvaluateRescheduleScheduledReservation(request);
                if (!evaluation.CanProceed)
                {
                    return new ReservationAdjustmentPreviewResponse
                    {
                        CanReschedule = false,
                        Message = evaluation.Message
                    };
                }

                return new ReservationAdjustmentPreviewResponse
                {
                    CanReschedule = true,
                    QueueExpected = evaluation.Forecast!.QueueExpected,
                    ReservedCapacityCount = evaluation.Forecast.ReservedCapacityCount,
                    ForecastWaitingCount = evaluation.Forecast.ForecastWaitingCount,
                    TargetStatusText = evaluation.Forecast.QueueExpected
                        ? ReservationDisplayHelper.GetStatusText((int)ReservationStatus.ScheduledQueueExpected)
                        : ReservationDisplayHelper.GetStatusText((int)ReservationStatus.Scheduled),
                    Message = evaluation.Message,
                    ScheduledStartTimeText = evaluation.ReservedStartTime.ToString("yyyy-MM-dd HH:mm"),
                    ScheduledEndTimeText = evaluation.ReservedEndTime.ToString("yyyy-MM-dd HH:mm")
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "預覽調整未來預約影響時發生錯誤");
                return new ReservationAdjustmentPreviewResponse
                {
                    CanReschedule = false,
                    Message = "無法預覽這次調整的影響，請稍後再試"
                };
            }
        }

        public void AutoCompleteExpiredReservations()
        {
            try
            {
                using var connection = _dbManager.CreateConnection();
                connection.Open();

                // 這個流程的目的很明確：
                // 找出所有已超時但狀態還停在使用中的預約，一次改成 Completed（見 RepositorySqlHelper.CompleteExpiredReservations）。
                //
                // 效能：以前每結束一筆就觸發一次補位與通知；同一台設備有 30 筆同時到期，就跑 30 次補位。
                // 現在先全部結束，再「每台有空出名額的設備」補位一次、通知一次。
                var endedEquipmentIds = RepositorySqlHelper.CompleteExpiredReservations(connection, null, _clock.Now);
                foreach (var equipmentId in endedEquipmentIds)
                {
                    try
                    {
                        // 預約結束後，要立刻嘗試推進排隊，避免設備空著。
                        _queueProcessingCoordinator.ProcessEquipmentQueue(equipmentId);
                        _equipmentStateNotifier.Notify(equipmentId);
                    }
                    catch (Exception ex)
                    {
                        // 一台設備失敗不影響其他設備。
                        _logger.LogError(ex, "過期預約結束後補位時發生錯誤（設備 {EquipmentId}）", equipmentId);
                    }
                }

                // 過期預約處理完後，再檢查是否有已到預約時間的 Scheduled / ScheduledQueueExpected 預約。
                // 這樣背景服務每次跑時，就能一起推進未來預約的狀態流轉。
                ProcessDueScheduledReservations();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "檢查過期預約時發生錯誤");
            }
        }

        // 這是重構後第一批真正搬出來的 SQL 查詢。
        // 讀取類查詢通常比寫入安全，很適合拿來當重構起手式。
        // 這一輪再把 Dictionary 收斂成明確 DTO，讓欄位意義更清楚。
        public List<ActiveReservationItem> GetActiveReservations(string userKey)
        {
            // 查詢不再順便做寫入：以前每次開「我的預約」都會先跑一整套過期處理（結束預約、補位、到點流轉），
            // 讀取頁面變成會改資料，也拖慢頁面。過期處理交給背景服務（每分鐘一次）。
            // 為了不在這一分鐘內顯示「時間其實已經到了」的預約，SQL 直接排除使用時間已過的紀錄。
            using var connection = _dbManager.CreateConnection();
            // 會員自己的清單原本就不填 StatusText / StatusCssClass（畫面自己顯示），維持原樣。
            return connection.Query<ActiveReservationItem>(
                ActiveReservationSelectSql + @"
                WHERE r.UserId = @UserId AND r.Status = @Status
                  AND DATEADD(MINUTE, e.AvailableTime, r.StartTime) > @Now
                ORDER BY r.StartTime DESC",
                new { UserId = userKey, Status = (int)ReservationStatus.InProgress, Now = _clock.Now }).ToList();
        }

        public List<ScheduledReservationItem> GetScheduledReservations(string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            var rows = connection.Query<ScheduledReservationRow>(
                ScheduledReservationSelectSql + @"
                WHERE r.UserId = @UserId
                  AND r.Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)
                ORDER BY r.ReservedStartTime ASC",
                new
                {
                    UserId = userKey,
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected
                }).ToList();

            // 先把查詢結果全部讀完、關掉連線，再逐筆估算風險（估算本身會再查資料庫）。
            return rows.Select(CreateScheduledReservationItem).ToList();
        }

        public List<WaitingReservationItem> GetWaitingQueues(string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            var items = connection.Query<WaitingReservationItem>(
                WaitingReservationSelectSql + @"
                WHERE wq.UserId = @UserId
                ORDER BY COALESCE(wq.QueuePosition, wq.Position)",
                new { UserId = userKey }).ToList();

            return FillQueueTypeText(items);
        }

        // 取得某位使用者的歷史紀錄（已完成、已取消），依預約時間新到舊。
        // since：只取這個時間（含）之後的紀錄；null 代表全部。
        // 為什麼用「篩選」而不是刪除：以前讀「我的預約」時會順手刪掉一個月前的紀錄，
        // 讀取動作改到資料，而且刪了就救不回來。現在資料一律保留，畫面要顯示多久由呼叫端決定。
        // 之後若真的要清舊資料，應該另做排程或管理功能，不要放回讀取流程裡。
        //
        // 使用時間已到、但背景服務（每分鐘一次）還沒把它改成已完成的使用中預約，也先放進歷史並顯示成「已完成」，
        // 結束時間用「開始時間 + 使用時間」。否則它會從「使用中」清單消失（那邊已排除時間已到的紀錄），
        // 卻還沒出現在歷史，使用者最多一分鐘兩邊都找不到。這裡只是顯示，不改資料。
        public List<HistoryReservationItem> GetHistoryReservations(string userKey, DateTime? since = null)
        {
            using var connection = _dbManager.CreateConnection();
            var items = connection.Query<HistoryReservationItem>(@"
                SELECT r.Id,
                       r.EquipmentId,
                       e.equipmentName AS EquipmentName,
                       r.UserId,
                       r.StartTime,
                       CASE WHEN r.Status = @InProgressStatus
                            THEN DATEADD(MINUTE, e.AvailableTime, r.StartTime)
                            ELSE r.EndTime END AS EndTime,
                       r.ReservationTime,
                       CASE WHEN r.Status = @InProgressStatus THEN @CompletedStatus ELSE r.Status END AS Status
                FROM Reservations r
                INNER JOIN Equipment e ON r.EquipmentId = e.Id
                WHERE r.UserId = @UserId
                  AND (r.Status IN (@CompletedStatus, @CancelledStatus)
                       OR (r.Status = @InProgressStatus AND DATEADD(MINUTE, e.AvailableTime, r.StartTime) <= @Now))
                  AND (@Since IS NULL OR r.ReservationTime >= @Since)
                ORDER BY r.ReservationTime DESC",
                new
                {
                    UserId = userKey,
                    Since = since,
                    Now = _clock.Now,
                    InProgressStatus = (int)ReservationStatus.InProgress,
                    CompletedStatus = (int)ReservationStatus.Completed,
                    CancelledStatus = (int)ReservationStatus.Cancelled
                }).ToList();

            foreach (var item in items)
            {
                item.StatusText = ReservationDisplayHelper.GetStatusText(item.Status);
                item.StatusCssClass = ReservationDisplayHelper.GetStatusCssClass(item.Status);
            }

            return items;
        }

        public Equipment? GetEquipmentById(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            return RepositorySqlHelper.GetEquipmentById(connection, equipmentId);
        }

        public int GetCurrentUsers(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            return RepositorySqlHelper.GetCurrentUsers(connection, equipmentId);
        }

        public List<ScheduledReservationItem> GetAllScheduledReservations()
        {
            using var connection = _dbManager.CreateConnection();
            var rows = connection.Query<ScheduledReservationRow>(
                ScheduledReservationSelectSql + @"
                WHERE r.Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)
                ORDER BY r.ReservedStartTime, r.Id",
                new
                {
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected
                }).ToList();

            return rows.Select(CreateScheduledReservationItem).ToList();
        }

        public List<ActiveReservationItem> GetAllActiveReservations()
        {
            using var connection = _dbManager.CreateConnection();
            var items = connection.Query<ActiveReservationItem>(
                ActiveReservationSelectSql + @"
                WHERE r.Status = @Status
                ORDER BY r.StartTime DESC",
                new { Status = (int)ReservationStatus.InProgress }).ToList();

            // 後台清單要顯示狀態文字與樣式。
            foreach (var item in items)
            {
                item.StatusText = ReservationDisplayHelper.GetStatusText(item.Status);
                item.StatusCssClass = ReservationDisplayHelper.GetStatusCssClass(item.Status);
            }

            return items;
        }

        public List<WaitingReservationItem> GetAllWaitingReservations()
        {
            using var connection = _dbManager.CreateConnection();
            var items = connection.Query<WaitingReservationItem>(
                WaitingReservationSelectSql + @"
                ORDER BY wq.EquipmentId, COALESCE(wq.QueuePosition, wq.Position)").ToList();

            return FillQueueTypeText(items);
        }

        public EquipmentReservationChainResponse GetEquipmentReservationChain(byte equipmentId)
        {
            var equipment = GetEquipmentById(equipmentId);
            if (equipment == null)
            {
                return new EquipmentReservationChainResponse
                {
                    EquipmentId = equipmentId
                };
            }

            return new EquipmentReservationChainResponse
            {
                EquipmentId = equipmentId,
                EquipmentName = equipment.equipmentName,
                ScheduledReservations = GetAllScheduledReservations()
                    .Where(r => r.EquipmentId == equipmentId)
                    .OrderBy(r => r.ReservedStartTime)
                    .ToList(),
                ActiveReservations = GetAllActiveReservations()
                    .Where(r => r.EquipmentId == equipmentId)
                    .OrderBy(r => r.StartTime)
                    .ToList(),
                WaitingReservations = GetAllWaitingReservations()
                    .Where(r => r.EquipmentId == equipmentId)
                    .OrderBy(r => r.Position)
                    .ToList()
            };
        }

        // 這個方法會回傳某個時段已被未來預約保留掉的名額數。
        // 後面立即預約與未來預約都會用到它，避免不同流程各算一套。
        public int GetReservedCapacityCount(
            byte equipmentId,
            DateTime reservedStartTime,
            DateTime reservedEndTime,
            int? excludeReservationId = null)
        {
            // SQL 搬到 RepositorySqlHelper，排隊補位（QueueRepository）也用同一份。
            using var connection = _dbManager.CreateConnection();
            return RepositorySqlHelper.GetReservedCapacityCount(
                connection, equipmentId, reservedStartTime, reservedEndTime, excludeReservationId);
        }

        // 排隊類型的中文說明不在資料表，查完後補上（QueueType 為 NULL 的舊資料已在 SQL 換成 1）。
        private static List<WaitingReservationItem> FillQueueTypeText(List<WaitingReservationItem> items)
        {
            foreach (var item in items)
            {
                item.QueueTypeText = ReservationDisplayHelper.GetQueueTypeText(item.QueueType);
            }

            return items;
        }

        // 這個檢查對應目前舊系統的規則：
        // 先只擋掉同設備、而且仍在使用中的重複預約。
        private bool HasActiveReservationForSameEquipment(byte equipmentId, string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<int>(@"
                SELECT COUNT(*)
                FROM Reservations
                WHERE EquipmentId = @EquipmentId
                  AND UserId = @UserId
                  AND Status = @Status",
                new { EquipmentId = equipmentId, UserId = userKey, Status = (int)ReservationStatus.InProgress }) > 0;
        }

        // 第二階段規則：若使用者已在其他設備使用中，先不要再建立未來預約。
        private bool HasAnyInProgressReservation(string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<int>(@"
                SELECT COUNT(*)
                FROM Reservations
                WHERE UserId = @UserId
                  AND Status = @Status",
                new { UserId = userKey, Status = (int)ReservationStatus.InProgress }) > 0;
        }

        // 同一個人在相同時間區間內，不應該有互相重疊的未來預約。
        private bool HasScheduledReservationConflict(
            string userKey,
            DateTime reservedStartTime,
            DateTime reservedEndTime,
            int? excludeReservationId = null)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<int>(@"
                SELECT COUNT(*)
                FROM Reservations
                WHERE UserId = @UserId
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)
                  AND (@ExcludeReservationId IS NULL OR Id <> @ExcludeReservationId)
                  AND ReservedStartTime < @ReservedEndTime
                  AND ReservedEndTime > @ReservedStartTime",
                new
                {
                    UserId = userKey,
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected,
                    ExcludeReservationId = excludeReservationId, // null 會送出資料庫的 NULL
                    ReservedStartTime = reservedStartTime,
                    ReservedEndTime = reservedEndTime
                }) > 0;
        }

        // 這個檢查是為了避免同一個人重複插入相同設備的排隊資料。
        private bool IsUserInWaitingQueue(byte equipmentId, string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<int>(@"
                SELECT COUNT(*)
                FROM WaitingQueue
                WHERE EquipmentId = @EquipmentId
                  AND UserId = @UserId",
                new { EquipmentId = equipmentId, UserId = userKey }) > 0;
        }

        // 這裡把未來預約建立前的推算邏輯集中在 Repository，
        // 讓真正寫入資料時也會用同一套規則，不會只在畫面查詢時看起來正確。
        private FutureReservationForecast BuildFutureReservationForecast(
            Equipment equipment,
            DateTime reservedStartTime,
            DateTime reservedEndTime,
            int? excludeReservationId = null)
        {
            var currentTaiwanTime = _clock.Now;
            var minutesUntilStart = Math.Max(0, (int)(reservedStartTime - currentTaiwanTime).TotalMinutes);

            var currentUsers = GetCurrentUsers(equipment.Id);
            var currentWaitingCount = GetCurrentWaitingCount(equipment.Id);
            var reservedCapacityCount = GetReservedCapacityCount(
                equipment.Id,
                reservedStartTime,
                reservedEndTime,
                excludeReservationId);

            if (reservedCapacityCount >= equipment.MaxUsers)
            {
                return new FutureReservationForecast
                {
                    HasReservedCapacityConflict = true,
                    ReservedCapacityCount = reservedCapacityCount,
                    ForecastWaitingCount = currentWaitingCount,
                    Message = "此時段的保留名額已滿，請改選其他時間"
                };
            }

            var effectiveCapacityAtTarget = Math.Max(0, equipment.MaxUsers - reservedCapacityCount);
            if (effectiveCapacityAtTarget <= 0)
            {
                return new FutureReservationForecast
                {
                    HasReservedCapacityConflict = true,
                    ReservedCapacityCount = reservedCapacityCount,
                    ForecastWaitingCount = currentWaitingCount,
                    Message = "此時段已無可再分配的容量，請改選其他時間"
                };
            }

            var availableStartsNow = Math.Max(0, equipment.MaxUsers - currentUsers);
            var fullCyclesBeforeSlot = equipment.AvailableTime <= 0
                ? 0
                : minutesUntilStart / equipment.AvailableTime;
            var theoreticalStartsBeforeSlot = availableStartsNow + (fullCyclesBeforeSlot * equipment.MaxUsers);
            var forecastWaitingCount = Math.Max(0, currentWaitingCount - theoreticalStartsBeforeSlot);

            if (forecastWaitingCount >= effectiveCapacityAtTarget)
            {
                return new FutureReservationForecast
                {
                    QueueExpected = true,
                    ReservedCapacityCount = reservedCapacityCount,
                    ForecastWaitingCount = forecastWaitingCount,
                    Message = $"依目前隊列推算，到這個時段時前面可能仍有 {forecastWaitingCount} 人在等待。若仍要預約，系統會在你確認後建立預約，並在到點時排入隊尾。"
                };
            }

            return new FutureReservationForecast
            {
                ReservedCapacityCount = reservedCapacityCount,
                ForecastWaitingCount = forecastWaitingCount,
                Message = $"此時段可預約，目前已保留名額 {reservedCapacityCount}/{equipment.MaxUsers}。"
            };
        }

        private int GetCurrentWaitingCount(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId",
                new { EquipmentId = equipmentId });
        }

        // 加入排隊的邏輯目前很適合先獨立成小方法，
        // 之後如果排隊規則改版，只需要來這裡改。
        private int AddToWaitingQueue(byte equipmentId, string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            return AddToWaitingQueue(connection, equipmentId, userKey, null, 1);
        }

        // 這個版本是給第二階段「預約到點轉排隊」使用。
        // 會同時把 ReservationId / QueueType 寫進去，讓之後排到時能回頭更新同一筆預約。
        // transaction：預約到點轉排隊時，和「改成排隊中」放在同一個交易（見 ProcessDueScheduledReservations）。
        private int AddToWaitingQueue(SqlConnection connection, byte equipmentId, string userKey, int? reservationId, int queueType,
            IDbTransaction? transaction = null)
        {
            var queueTime = _clock.Now;

            // 索引提示：在交易裡只碰自己這台設備的排隊資料，避免和別台設備的交易死結（見 RepositorySqlHelper）。
            var queueCount = connection.ExecuteScalar<int>(
                $"SELECT COUNT(*) FROM WaitingQueue {RepositorySqlHelper.WaitingQueueByEquipmentHint} WHERE EquipmentId = @EquipmentId",
                new { EquipmentId = equipmentId },
                transaction);
            var position = queueCount + 1;

            connection.Execute(@"
                INSERT INTO WaitingQueue
                (
                    EquipmentId,
                    UserId,
                    QueueTime,
                    Position,
                    ReservationId,
                    QueueType,
                    QueueStatus,
                    QueuedAt,
                    QueuePosition,
                    ExpectedAvailableTime
                )
                VALUES
                (
                    @EquipmentId,
                    @UserId,
                    @QueueTime,
                    @Position,
                    @ReservationId,
                    @QueueType,
                    @QueueStatus,
                    @QueuedAt,
                    @QueuePosition,
                    @ExpectedAvailableTime
                )",
                new
                {
                    EquipmentId = equipmentId,
                    UserId = userKey,
                    QueueTime = queueTime,
                    Position = position,
                    ReservationId = reservationId, // 一般排隊是 null → 存 NULL
                    QueueType = queueType,
                    QueueStatus = 1, // 1 = 排隊中
                    QueuedAt = queueTime,
                    QueuePosition = position,
                    ExpectedAvailableTime = (DateTime?)null
                },
                transaction);

            return position;
        }

        // 目前維持舊系統的簡化估算方式：
        // 排隊順位 * 設備平均使用時間。
        // 預估排第 queuePosition 位要等幾分鐘（AvailableTime 的單位本來就是分鐘）。
        //
        // 做法：把設備的每個名額想成一個「什麼時候會空出來」的時間：
        // - 正在使用的名額：開始時間 + 使用時間；
        // - 保留給未來預約的名額（接下來這段使用時間內會開始的預約）：那筆預約的結束時間，
        //   因為現在開始用會壓到它，要等它用完才輪得到；
        // - 其他沒人用的名額：現在。
        // 再依排隊順序，每一位都拿「最早空出來」的名額，用完 AvailableTime 後那個名額再空出來。
        // 輪到第 queuePosition 位時，那個名額空出的時間減掉現在，就是預估等待分鐘數（無條件進位）。
        //
        // 沒有算進去的：更後面才開始的未來預約、使用者提早結束。之後要更準，從這裡擴充。
        private int CalculateEstimatedWaitTime(Equipment equipment, int queuePosition, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            var runningStarts = connection.Query<DateTime>(
                "SELECT StartTime FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = @Status",
                new { EquipmentId = equipment.Id, Status = (int)ReservationStatus.InProgress }).ToList();

            var slotFreeTimes = runningStarts
                .Select(start => start.AddMinutes(equipment.AvailableTime))
                .ToList();

            // 和 GetReservedCapacityCount 用同樣的條件找出保留名額的預約（時段和「現在開始用一次」重疊）。
            var reservedEnds = connection.Query<DateTime>(@"
                SELECT ReservedEndTime
                FROM Reservations
                WHERE EquipmentId = @EquipmentId
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)
                  AND ReservedStartTime < @WindowEnd
                  AND ReservedEndTime > @Now
                ORDER BY ReservedEndTime",
                new
                {
                    EquipmentId = equipment.Id,
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected,
                    WindowEnd = now.AddMinutes(equipment.AvailableTime),
                    Now = now
                });
            foreach (var reservedEnd in reservedEnds)
            {
                if (slotFreeTimes.Count >= equipment.MaxUsers)
                {
                    break;
                }
                slotFreeTimes.Add(reservedEnd);
            }

            while (slotFreeTimes.Count < Math.Max(1, (int)equipment.MaxUsers))
            {
                slotFreeTimes.Add(now);
            }

            var freeAt = now;
            for (var position = 1; position <= Math.Max(1, queuePosition); position++)
            {
                slotFreeTimes.Sort();
                freeAt = slotFreeTimes[0] < now ? now : slotFreeTimes[0];
                slotFreeTimes[0] = freeAt.AddMinutes(equipment.AvailableTime);
            }

            return Math.Max(0, (int)Math.Ceiling((freeAt - now).TotalMinutes));
        }

        // 開放時間檢查先維持原規則，之後若有跨日營業需求再另外擴充。
        // 和排隊補位共用同一個判斷（見 RepositorySqlHelper.IsWithinOperatingHours）。
        private static bool IsWithinOperatingHours(Equipment equipment, DateTime currentTime) =>
            RepositorySqlHelper.IsWithinOperatingHours(equipment, currentTime);

        // 用小方法包住 INSERT，可以讓主流程更像在讀業務規則。
        private void InsertReservation(Reservation reservation)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            InsertReservation(reservation, connection);
        }

        private void InsertReservation(Reservation reservation, SqlConnection connection)
        {
            RepositorySqlHelper.InsertReservation(connection, reservation);
        }

        // 這是 Repository 內部使用的小工具方法，
        // 用來在需要時取回一筆完整的預約資料。
        private Reservation? GetReservationById(int reservationId)
        {
            // 只取改寫前有讀的 7 個欄位；Status 是 int，Dapper 會直接轉成 ReservationStatus 列舉。
            using var connection = _dbManager.CreateConnection();
            return connection.QueryFirstOrDefault<Reservation>(@"
                SELECT Id, EquipmentId, UserId, StartTime, EndTime, ReservationTime, Status
                FROM Reservations
                WHERE Id = @Id", new { Id = reservationId });
        }

        // 這個小工具專門給管理者調整未來預約使用。
        // 只抓仍處於 Scheduled / ScheduledQueueExpected 的資料，
        // 這樣可以避免誤把已開始或已結束的預約拿去調整時段。
        private Reservation? GetManageableScheduledReservation(int reservationId)
        {
            // 只取改寫前有讀的 11 個欄位（可為 NULL 的欄位對應到 Reservation 的可空屬性）。
            using var connection = _dbManager.CreateConnection();
            return connection.QueryFirstOrDefault<Reservation>(@"
                SELECT Id, EquipmentId, UserId, StartTime, EndTime, ReservationTime, Status,
                       ReservedStartTime, ReservedEndTime, DurationMinutes, ReservationType
                FROM Reservations
                WHERE Id = @Id
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)",
                new
                {
                    Id = reservationId,
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected
                });
        }

        // 這裡把「管理者調整時段前要做的檢查」集中起來，
        // 讓預覽與真正送出可以共用同一份判斷，不會一邊說可以、一邊寫入時才失敗。
        private RescheduleEvaluationResult EvaluateRescheduleScheduledReservation(
            AdminRescheduleReservationFormViewModel request)
        {
            var existingReservation = GetManageableScheduledReservation(request.ReservationId);
            if (existingReservation == null)
            {
                return RescheduleEvaluationResult.Fail("找不到可調整的未來預約，或該預約已經開始");
            }

            var equipment = GetEquipmentById(existingReservation.EquipmentId);
            if (equipment == null)
            {
                return RescheduleEvaluationResult.Fail("設備不存在");
            }

            if (!DateOnly.TryParse(request.ReservationDate, out var reservationDate))
            {
                return RescheduleEvaluationResult.Fail("新的預約日期格式不正確");
            }

            if (!TimeOnly.TryParse(request.SelectedSlotStartTime, out var slotStartTime))
            {
                return RescheduleEvaluationResult.Fail("新的預約時段格式不正確");
            }

            var taiwanTime = _clock.Now;
            var reservedStartTime = reservationDate.ToDateTime(slotStartTime);
            var reservedEndTime = reservedStartTime.AddMinutes(equipment.AvailableTime);
            var latestStartTime = reservationDate.ToDateTime(TimeOnly.MinValue)
                .Add(equipment.CloseTime)
                .AddMinutes(-equipment.AvailableTime);

            if (reservedStartTime <= taiwanTime)
            {
                return RescheduleEvaluationResult.Fail("新的預約時間必須晚於目前時間");
            }

            if (reservedStartTime.TimeOfDay < equipment.OpenTime || reservedStartTime > latestStartTime)
            {
                return RescheduleEvaluationResult.Fail("新的時段不在設備可預約範圍內");
            }

            if (HasScheduledReservationConflict(
                existingReservation.UserId,
                reservedStartTime,
                reservedEndTime,
                existingReservation.Id))
            {
                return RescheduleEvaluationResult.Fail("該會員在新的時段已有其他預約，請改選其他時間");
            }

            var forecast = BuildFutureReservationForecast(
                equipment,
                reservedStartTime,
                reservedEndTime,
                existingReservation.Id);

            if (forecast.HasReservedCapacityConflict)
            {
                return RescheduleEvaluationResult.Fail(forecast.Message);
            }

            return RescheduleEvaluationResult.Success(
                existingReservation,
                equipment,
                reservedStartTime,
                reservedEndTime,
                forecast,
                forecast.Message);
        }

        private ScheduledReservationItem CreateScheduledReservationItem(ScheduledReservationRow row)
        {
            // ReservedStartTime / ReservedEndTime 在資料表可為 NULL，但未來預約一定有值；
            // 真的遇到 NULL 時用 .Value 直接丟例外，和改寫前 reader.GetDateTime 的行為一樣，不默默變成 0001-01-01。
            var reservedStartTime = row.ReservedStartTime!.Value;
            var reservedEndTime = row.ReservedEndTime!.Value;
            var equipment = GetEquipmentById(row.EquipmentId);

            var forecast = equipment == null
                ? new FutureReservationForecast
                {
                    Message = "無法取得設備資料，暫時無法估算風險摘要"
                }
                : BuildFutureReservationForecast(equipment, reservedStartTime, reservedEndTime, row.Id);

            return new ScheduledReservationItem
            {
                Id = row.Id,
                EquipmentId = row.EquipmentId,
                EquipmentName = row.EquipmentName,
                UserId = row.UserId,
                ReservationTime = row.ReservationTime,
                ReservedStartTime = reservedStartTime,
                ReservedEndTime = reservedEndTime,
                DurationMinutes = row.DurationMinutes ?? 0,
                Status = row.Status,
                StatusText = ReservationDisplayHelper.GetStatusText(row.Status),
                StatusCssClass = ReservationDisplayHelper.GetStatusCssClass(row.Status),
                QueueExpected = row.Status == (int)ReservationStatus.ScheduledQueueExpected || forecast.QueueExpected,
                ReservedCapacityCount = forecast.ReservedCapacityCount,
                ForecastWaitingCount = forecast.ForecastWaitingCount,
                RiskSummary = BuildScheduledReservationRiskSummary(row.Status, forecast)
            };
        }

        private static string BuildScheduledReservationRiskSummary(int status, FutureReservationForecast forecast)
        {
            if (status == (int)ReservationStatus.ScheduledQueueExpected || forecast.QueueExpected)
            {
                return $"目前已保留 {forecast.ReservedCapacityCount} 個名額，推算前方仍可能有 {forecast.ForecastWaitingCount} 人等待，屆時可能轉入排隊尾端。";
            }

            return $"目前已保留 {forecast.ReservedCapacityCount} 個名額，依現況推算可正常開始使用。";
        }

        // 未來預約查詢的原始資料列（還沒做風險估算）。
        private class ScheduledReservationRow
        {
            public int Id { get; set; }
            public byte EquipmentId { get; set; }
            public string EquipmentName { get; set; } = string.Empty;
            public string UserId { get; set; } = string.Empty;
            public DateTime ReservationTime { get; set; }
            public DateTime? ReservedStartTime { get; set; }
            public DateTime? ReservedEndTime { get; set; }
            public int? DurationMinutes { get; set; }
            public int Status { get; set; }
        }

        // 這是第二階段「預約到點後流轉」的核心：
        // 1. 已到預約時間
        // 2. 設備還有空位就直接轉為使用中（就算有人在排隊：這個名額本來就保留給預約者，
        //    排隊補位會扣掉未來預約保留的名額，所以排隊的人不會佔到這一格）
        // 3. 否則把這筆預約併入排隊尾端，等後續依順位補上
        private void ProcessDueScheduledReservations()
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var dueReservations = GetDueScheduledReservations(connection);
            foreach (var reservation in dueReservations)
            {
                // 到點流轉一樣是「先看名額、再轉成使用中或排隊」，要和建立預約、補位共用設備鎖。
                // 每一筆預約處理完就釋放（using 範圍是這一圈迴圈），不會長時間佔住整台設備。
                EquipmentLock equipmentLock;
                try
                {
                    equipmentLock = EquipmentLock.Acquire(_dbManager, reservation.EquipmentId);
                }
                catch (EquipmentBusyException)
                {
                    // 這台設備正忙：先跳過這一筆，下一輪背景服務（約 1 分鐘後）會再處理，
                    // 不要讓一台設備的忙碌中斷其他設備的到點流轉。
                    continue;
                }

                using var heldEquipmentLock = equipmentLock;

                var equipment = RepositorySqlHelper.GetEquipmentById(connection, reservation.EquipmentId);
                if (equipment == null)
                {
                    continue;
                }

                var currentUsers = RepositorySqlHelper.GetCurrentUsers(connection, reservation.EquipmentId);

                // 以前多一個「沒人排隊」的條件，結果預約者到點時，只要有人排隊就得排到隊伍最後面，
                // 預約等於沒有用。現在排隊補位不會佔用保留給預約者的名額，到點時有空位就直接開始。
                if (currentUsers < equipment.MaxUsers)
                {
                    // 回傳 false 代表這筆預約在等鎖期間已被取消或處理，不再通知。
                    if (PromoteScheduledReservationToInProgress(connection, reservation.Id))
                    {
                        _equipmentStateNotifier.Notify(reservation.EquipmentId);
                    }
                    continue;
                }

                if (IsReservationAlreadyInQueue(connection, reservation.Id))
                {
                    continue;
                }

                // 先改狀態、成功了才加入排隊：
                // 如果這筆預約剛好被取消，狀態更新會影響 0 筆，就不會留下孤兒排隊紀錄。
                // 兩個寫入放在同一個交易：加入排隊失敗時，狀態一起還原成已預約，
                // 不會變成「排隊中卻沒有排隊紀錄」（那樣永遠不會被補位）；下一輪背景服務會再試這一筆。
                try
                {
                    // 遇到死結（錯誤 1205）時整組已還原，從頭再做一次（見 RepositorySqlHelper.WithDeadlockRetry）。
                    var queued = RepositorySqlHelper.WithDeadlockRetry(() =>
                    {
                        using var transaction = connection.BeginTransaction();
                        if (!MarkScheduledReservationAsWaiting(connection, transaction, reservation.Id))
                        {
                            return false; // 沒有寫入，Dispose 時結束交易
                        }

                        AddToWaitingQueue(connection, reservation.EquipmentId, reservation.UserId, reservation.Id, 2, transaction);
                        transaction.Commit();
                        return true;
                    });
                    if (!queued)
                    {
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    // 一筆失敗不影響其他預約的到點流轉。
                    _logger.LogError(ex, "預約 {ReservationId} 到點轉排隊時發生錯誤，已還原，下一輪再試", reservation.Id);
                    continue;
                }

                // 交易提交後才補位與通知畫面（補位會開別的連線讀資料）。
                // 併入排隊後立刻嘗試跑一次補位，
                // 這樣若前面隊列其實已可前進，就不用等下一輪背景服務。
                _queueProcessingCoordinator.ProcessEquipmentQueue(reservation.EquipmentId);
            }
        }

        private List<DueScheduledReservationInfo> GetDueScheduledReservations(SqlConnection connection)
        {
            // WHERE 已排除 ReservedStartTime 為 NULL 的資料，所以對應到不可空的 DateTime 沒有問題。
            return connection.Query<DueScheduledReservationInfo>(@"
                SELECT Id, EquipmentId, UserId, ReservedStartTime
                FROM Reservations
                WHERE Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)
                  AND ReservedStartTime IS NOT NULL
                  AND ReservedStartTime <= @CurrentTime
                ORDER BY ReservedStartTime, Id",
                new
                {
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected,
                    CurrentTime = _clock.Now
                }).ToList();
        }

        private static bool IsReservationAlreadyInQueue(SqlConnection connection, int reservationId)
        {
            return connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM WaitingQueue WHERE ReservationId = @ReservationId",
                new { ReservationId = reservationId }) > 0;
        }

        // 查出某筆預約屬於哪一台設備，用來在讀取完整資料前先拿到正確的設備鎖。
        private byte? GetReservationEquipmentId(int reservationId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<byte?>(
                "SELECT EquipmentId FROM Reservations WHERE Id = @Id",
                new { Id = reservationId });
        }

        // 只有「仍是未來預約狀態」的紀錄才轉成使用中；回傳是否真的有更新。
        private bool PromoteScheduledReservationToInProgress(SqlConnection connection, int reservationId)
        {
            var taiwanTime = _clock.Now;

            return connection.Execute(@"
                UPDATE Reservations
                SET Status = @Status,
                    StartTime = @StartTime,
                    ActualStartTime = @ActualStartTime
                WHERE Id = @Id
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)",
                new
                {
                    Status = (int)ReservationStatus.InProgress,
                    StartTime = taiwanTime,
                    ActualStartTime = taiwanTime,
                    Id = reservationId,
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected
                }) > 0;
        }

        // 只有「仍是未來預約狀態」的紀錄才轉成排隊中；回傳是否真的有更新。
        private static bool MarkScheduledReservationAsWaiting(SqlConnection connection, IDbTransaction transaction, int reservationId)
        {
            return connection.Execute(@"
                UPDATE Reservations
                SET Status = @Status
                WHERE Id = @Id
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)",
                new
                {
                    Status = (int)ReservationStatus.Waiting,
                    Id = reservationId,
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected
                },
                transaction) > 0;
        }

        private class DueScheduledReservationInfo
        {
            public int Id { get; set; }
            public byte EquipmentId { get; set; }
            public string UserId { get; set; } = string.Empty;
            public DateTime ReservedStartTime { get; set; }
        }

        private class RescheduleEvaluationResult
        {
            public bool CanProceed { get; private set; }
            public string Message { get; private set; } = string.Empty;
            public Reservation? ExistingReservation { get; private set; }
            public Equipment? Equipment { get; private set; }
            public DateTime ReservedStartTime { get; private set; }
            public DateTime ReservedEndTime { get; private set; }
            public FutureReservationForecast? Forecast { get; private set; }

            public static RescheduleEvaluationResult Fail(string message)
            {
                return new RescheduleEvaluationResult
                {
                    CanProceed = false,
                    Message = message
                };
            }

            public static RescheduleEvaluationResult Success(
                Reservation existingReservation,
                Equipment equipment,
                DateTime reservedStartTime,
                DateTime reservedEndTime,
                FutureReservationForecast forecast,
                string message)
            {
                return new RescheduleEvaluationResult
                {
                    CanProceed = true,
                    Message = message,
                    ExistingReservation = existingReservation,
                    Equipment = equipment,
                    ReservedStartTime = reservedStartTime,
                    ReservedEndTime = reservedEndTime,
                    Forecast = forecast
                };
            }
        }
    }
}
