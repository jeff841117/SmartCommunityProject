using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    public partial class ReservationRepository
    {
        // ── 取消與結束使用：會員自己操作、管理員強制操作 ──
        // 能不能取消／結束照 ReservationStatusRules 判斷；真正寫入的 UPDATE 也都帶狀態條件，
        // 查完到寫入之間若別人先改了狀態，影響 0 筆就回傳失敗，不會蓋掉別人的結果。
        // 成功後都會呼叫補位，讓空出來的名額馬上給排隊的人。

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

            // Dapper 對值元組是「依欄位順序」對應：SELECT 的順序要和 (EquipmentId, Status) 一致。
            var target = connection.QuerySingleOrDefault<(byte EquipmentId, int Status)?>(
                "SELECT EquipmentId, Status FROM Reservations WHERE Id = @Id AND UserId = @UserId",
                new { Id = reservationId, UserId = userKey });
            if (target == null || !ReservationStatusRules.CanEndUsage((ReservationStatus)target.Value.Status))
            {
                return false;
            }

            var equipmentId = target.Value.EquipmentId;

            // UPDATE 也要求「還是使用中」：查詢之後如果管理員或背景服務已經先結束了這筆，
            // 這裡會影響 0 筆並回傳失敗，不會蓋掉對方記下的結束時間，也不會多跑一次補位。
            var rowsAffected = connection.Execute(
                "UPDATE Reservations SET Status = @Status, EndTime = @EndTime WHERE Id = @Id AND Status = @InProgressStatus",
                new
                {
                    Status = (int)ReservationStatus.Completed,
                    EndTime = _clock.Now,
                    Id = reservationId,
                    InProgressStatus = (int)ReservationStatus.InProgress
                });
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

            // 欄位順序要和值元組一致（見 EndUsage）。
            var target = connection.QuerySingleOrDefault<(byte EquipmentId, int Status)?>(
                "SELECT EquipmentId, Status FROM Reservations WHERE Id = @Id",
                new { Id = reservationId });
            if (target == null || !ReservationStatusRules.CanEndUsage((ReservationStatus)target.Value.Status))
            {
                return false;
            }

            var equipmentId = target.Value.EquipmentId;

            var endedAt = _clock.Now;
            var rowsAffected = connection.Execute(@"
                UPDATE Reservations
                SET Status = @Status,
                    EndTime = @EndTime,
                    ActualEndTime = @ActualEndTime,
                    EndedByType = @EndedByType,
                    EndedByUserId = @EndedByUserId
                WHERE Id = @Id AND Status = @InProgressStatus", // 理由同 EndUsage：別人已先結束就不覆蓋結束者
                new
                {
                    Status = (int)ReservationStatus.Completed,
                    EndTime = endedAt,          // 兩個欄位用同一個時間點，避免差幾微秒
                    ActualEndTime = endedAt,
                    EndedByType = 2, // 2 = 管理者結束
                    EndedByUserId = managerUserId, // null 會存成資料庫的 NULL
                    Id = reservationId,
                    InProgressStatus = (int)ReservationStatus.InProgress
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
    }
}
