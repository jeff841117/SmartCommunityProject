using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    public partial class ReservationRepository
    {
        // ── 管理員改期：先試算（預覽）、確認後才真的改 ──
        // 預覽和正式改期共用 EvaluateRescheduleScheduledReservation，兩邊的判斷不會不一致。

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

        // 查出某筆預約屬於哪一台設備，用來在讀取完整資料前先拿到正確的設備鎖。
        private byte? GetReservationEquipmentId(int reservationId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<byte?>(
                "SELECT EquipmentId FROM Reservations WHERE Id = @Id",
                new { Id = reservationId });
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
