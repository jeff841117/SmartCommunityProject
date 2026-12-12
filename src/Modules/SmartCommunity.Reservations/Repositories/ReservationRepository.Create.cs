using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    public partial class ReservationRepository
    {
        // ── 建立預約：立即預約（有名額就開始、沒有就排隊）與未來預約 ──
        // 會員按「立即預約」「預約未來時段」都從這裡進來；共用的寫入方法（新增預約、加入排隊）在 ReservationRepository.cs。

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
    }
}
