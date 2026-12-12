using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    public partial class ReservationRepository
    {
        // ── 背景流轉：由 ExpiredReservationCheckerService 每分鐘呼叫 ──
        // 1. 結束時間已到的使用中預約 → 已完成，並補位
        // 2. 開始時間已到的未來預約 → 有名額就開始，沒有就加入排隊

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
    }
}
