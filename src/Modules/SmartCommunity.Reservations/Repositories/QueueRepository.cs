using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    // QueueRepository 專門處理排隊資料表的讀寫。
    // 目標是讓 Service 不需要直接碰 SQL。
    //
    // 已改用 Dapper：
    // - 查詢結果依「欄位名稱 = 屬性名稱」自動轉成物件；可為 NULL 的欄位在 SQL 裡用 ISNULL 給預設值（見 WaitingQueueColumns）。
    // - 補位流程的多個步驟共用同一條已開啟的連線（connection.Open() 之後傳進各個小方法），Dapper 會直接沿用不會關掉它。
    // - 參數一律用匿名物件傳入，不再手動 AddWithValue。
    //
    // 交易保護（第二批修正）：
    // - 補位一位、取消排隊、管理者取消排隊都要連續寫好幾張表，每一組寫入包在一個 SQL 交易裡，
    //   中途失敗就整組還原，不會留下「已經在用卻還在排隊」「排隊紀錄刪了、預約還是排隊中」這種半套資料。
    // - 交易進行中，同一條連線上的每個指令都要帶 transaction 參數（SqlClient 的規定），所以小方法都多一個 transaction 參數。
    // - 通知畫面（EquipmentStateNotifier）會開另一條連線讀資料，一定要等交易提交之後才呼叫；
    //   提交前呼叫會被自己交易持有的鎖卡住。
    public class QueueRepository
    {
        // 排隊清單的欄位與排序（補位、畫面都用這個順序）：
        // 先看順位（新欄位 QueuePosition，舊資料沒有就用 Position），同順位再依加入時間。
        // QueueType / QueueStatus 是後來加的欄位，舊資料是 NULL，一律視為 1（一般排隊 / 排隊中）。
        private const string WaitingQueueSelectSql = @"
            SELECT
                Id,
                EquipmentId,
                UserId,
                QueueTime,
                Position,
                ReservationId,
                ISNULL(QueueType, 1) AS QueueType,
                ISNULL(QueueStatus, 1) AS QueueStatus
            FROM WaitingQueue
            WHERE EquipmentId = @EquipmentId
            ORDER BY COALESCE(QueuePosition, Position), QueueTime";

        private readonly DBmanager _dbManager;
        private readonly EquipmentStateNotifier _equipmentStateNotifier;

        private readonly TaiwanClock _clock;

        // 錯誤紀錄改用 ILogger（原因同 ReservationRepository）；測試手動 new 時沒給就用 NullLogger。
        private readonly ILogger<QueueRepository> _logger;

        public QueueRepository(
            DBmanager dbManager,
            EquipmentStateNotifier equipmentStateNotifier,
            TaiwanClock? clock = null,
            ILogger<QueueRepository>? logger = null)
        {
            _clock = clock ?? TaiwanClock.System;   // 台灣時間來源（見 Services/TaiwanClock.cs）
            _logger = logger ?? NullLogger<QueueRepository>.Instance;
            _dbManager = dbManager;
            _equipmentStateNotifier = equipmentStateNotifier;
        }

        public void ProcessAllQueues()
        {
            // 先統一補做一次全部設備的過期處理，再逐台補位（每一台都會跑到，不會漏）。
            CompleteExpiredReservations(null);

            foreach (var equipmentId in GetAllEquipmentIds())
            {
                ProcessEquipmentQueue(equipmentId);
            }
        }

        public void ProcessEquipmentQueue(byte equipmentId)
        {
            int? currentQueueId = null; // 正在補位的排隊紀錄，失敗時寫進 log
            try
            {
                // 只結束「這一台」的過期預約。
                // 以前這裡會順便結束所有設備的過期預約，卻只補這一台：背景服務處理 A 設備時，
                // B 設備的預約被順便改成已完成，輪到 B 時更新影響 0 筆就跳過，B 的排隊者一直補不上。
                CompleteExpiredReservations(equipmentId);

                var equipment = GetEquipmentById(equipmentId);
                if (equipment == null)
                {
                    return;
                }

                // 取消、結束使用、背景服務、到點流轉都可能同時觸發補位。
                // 沒有鎖時，多個請求會同時讀到同一位排隊者，重複補位而超出名額
                // （並行測試實測：空出 1 個名額、同時觸發 10 次，會補上 9 人）。
                // 和建立預約共用同一把設備鎖，所以「新預約」和「補位」也不會互搶名額。
                using var equipmentLock = EquipmentLock.Acquire(_dbManager, equipmentId);

                using var connection = _dbManager.CreateConnection();
                connection.Open();

                // 這裡的核心想法：
                // 只要設備還有「可以現在開始用」的名額，而且還有人在排隊，就持續把最前面的人補上去。
                // 名額的算法和立即預約相同（RepositorySqlHelper.GetAvailableSlotsNow）：
                // 最大人數扣掉使用中的人，再扣掉接下來一段使用時間內已被未來預約保留的名額。
                // 不在開放時間內就不補位，和立即預約一樣；開放後由背景服務每分鐘的 ProcessAllQueues 補上。
                var now = _clock.Now;
                var availableSlots = RepositorySqlHelper.IsWithinOperatingHours(equipment, now)
                    ? RepositorySqlHelper.GetAvailableSlotsNow(connection, equipment, now)
                    : 0;
                var waitingList = GetWaitingQueue(connection, equipmentId);

                while (availableSlots > 0 && waitingList.Count > 0)
                {
                    var nextInQueue = waitingList[0];
                    var promoted = false;
                    currentQueueId = nextInQueue.Id;

                    // 補一位的所有寫入（轉成使用中、標記已轉換、移除排隊、重算順位）放在同一個交易：
                    // 任何一步失敗都整組還原，例外往外丟到下面的 catch 記錄錯誤，這一輪補位停止，
                    // 排隊紀錄還在，下一次觸發補位（或背景服務每分鐘的保底）會再試。
                    // 遇到死結（錯誤 1205）時整組已還原，從頭再補這一位（見 RepositorySqlHelper.WithDeadlockRetry）。
                    RepositorySqlHelper.WithDeadlockRetry(() =>
                    {
                        promoted = false;
                        using (var transaction = connection.BeginTransaction())
                        {
                            // 補位前先再確認一次，避免排隊者其實已經有相同設備的使用中預約。
                            if (!HasActiveReservationForSameEquipment(connection, transaction, equipmentId, nextInQueue.UserId))
                            {
                                var taiwanTime = _clock.Now;

                                if (nextInQueue.ReservationId.HasValue && nextInQueue.ReservationId.Value > 0)
                                {
                                    // 原本那筆預約如果已被取消，更新會影響 0 筆：這時不算補位成功，名額留給下一位。
                                    promoted = PromoteQueuedReservationToInProgress(connection, transaction, nextInQueue.ReservationId.Value, taiwanTime);
                                }
                                else
                                {
                                    var reservation = new Reservation
                                    {
                                        EquipmentId = equipmentId,
                                        UserId = nextInQueue.UserId,
                                        StartTime = taiwanTime,
                                        ReservationTime = taiwanTime,
                                        Status = ReservationStatus.InProgress
                                    };

                                    RepositorySqlHelper.InsertReservation(connection, reservation, transaction);
                                    promoted = true;
                                }
                            }

                            MarkQueueEntryConverted(connection, transaction, nextInQueue.Id);
                            RemoveFromQueue(connection, transaction, nextInQueue.Id);
                            RecalculateQueuePositions(connection, transaction, equipmentId);
                            transaction.Commit();
                        }
                        return true;
                    });

                    if (promoted)
                    {
                        availableSlots--;
                    }

                    waitingList = GetWaitingQueue(connection, equipmentId);

                    // 新手可以把這裡想成「同步畫面狀態」：
                    // 交易提交、資料庫補位完成之後，才通知觀察者更新目前人數與排隊資訊。
                    _equipmentStateNotifier.Notify(equipmentId);

                    if (promoted)
                    {
                        NotifyUserPromotedFromQueue(nextInQueue.UserId, equipment.equipmentName);
                    }
                }
            }
            catch (EquipmentBusyException)
            {
                // 等不到鎖代表另一個請求正在處理同一台設備的補位，它會把該補的人補上，這次直接略過即可。
                _logger.LogInformation("設備 {EquipmentId} 正由其他請求處理排隊，略過本次補位", equipmentId);
            }
            catch (Exception ex)
            {
                // 補位交易失敗會整組還原，排隊紀錄還在，下一輪會再試同一位。
                // 若同一筆排隊紀錄一直失敗（例如資料有問題），會擋住後面的人：看 log 裡的 QueueId，由管理員從後台取消這筆排隊。
                _logger.LogError(ex, "處理設備 {EquipmentId} 排隊時發生錯誤（排隊紀錄 {QueueId}）", equipmentId, currentQueueId);
            }
        }

        public Equipment? GetEquipmentById(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            return RepositorySqlHelper.GetEquipmentById(connection, equipmentId);
        }

        public int GetCurrentUsers(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            return GetCurrentUsers(connection, equipmentId);
        }

        // 讀取指定設備的排隊清單。
        // 依 QueueTime 排序，代表越早排隊的人越前面。
        public List<WaitingQueue> GetWaitingQueue(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            return GetWaitingQueue(connection, equipmentId);
        }

        // 取消排隊不是只有刪資料而已。
        // 真正的流程是：
        // 1. 先確認這筆資料是目前這位使用者的
        // 2. 刪除排隊記錄
        // 3. 重算順位
        // 4. 再檢查有沒有人現在可以遞補上設備
        public bool CancelQueue(int queueId, string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var target = connection.QueryFirstOrDefault<QueueEntryTarget>(
                "SELECT EquipmentId, ReservationId FROM WaitingQueue WHERE Id = @Id AND UserId = @UserId",
                new { Id = queueId, UserId = userKey });

            if (target == null)
            {
                return false;
            }

            byte? equipmentId = target.EquipmentId;
            var reservationId = target.ReservationId;

            // 取消排隊要和補位共用設備鎖：
            // 否則補位流程可能已經讀到這位排隊者，取消後仍替他建立一筆使用中預約；
            // 重算順位也可能和新加入排隊的「COUNT + 1」撞號。
            // 後面的 DELETE 帶著 Id 條件，若等鎖期間已被補位移除，會影響 0 筆並回傳 false。
            using var equipmentLock = EquipmentLock.Acquire(_dbManager, equipmentId.Value);

            // 刪排隊、取消原預約、重算順位放在同一個交易：中途失敗整組還原，例外往上丟（畫面會顯示系統錯誤），
            // 不會出現「排隊紀錄刪了、原預約卻還是排隊中」。
            // 遇到死結（錯誤 1205）時整組已還原，從頭再做一次（見 RepositorySqlHelper.WithDeadlockRetry）。
            var cancelled = RepositorySqlHelper.WithDeadlockRetry(() =>
            {
                using (var transaction = connection.BeginTransaction())
                {
                    var rowsAffected = connection.Execute(
                        "DELETE FROM WaitingQueue WHERE Id = @Id AND UserId = @UserId",
                        new { Id = queueId, UserId = userKey },
                        transaction);
                    if (rowsAffected <= 0)
                    {
                        return false; // 沒有寫入任何東西，交易直接結束（Dispose 時還原）
                    }

                    // 如果這筆排隊其實是由未來預約轉進來，
                    // 使用者取消排隊時，也要同步把原本的 Reservation 改成取消。
                    if (reservationId.HasValue)
                    {
                        connection.Execute(@"
                            UPDATE Reservations
                            SET Status = @Status,
                                CancelledAt = @CancelledAt
                            WHERE Id = @Id",
                            new
                            {
                                Status = (int)ReservationStatus.Cancelled,
                                CancelledAt = _clock.Now,
                                Id = reservationId.Value
                            },
                            transaction);
                    }

                    // 新手可以把這裡想成：有人離隊後，後面的人順位要往前補。
                    RecalculateQueuePositions(connection, transaction, equipmentId.Value);
                    transaction.Commit();
                }
                return true;
            });
            if (!cancelled)
            {
                return false;
            }

            // 交易提交後，再檢查這個設備是否有人可以立即補上（補位裡會通知畫面）。
            ProcessEquipmentQueue(equipmentId.Value);
            return true;
        }

        // 使用者從「我的預約」取消一筆「排隊中」（預約到點轉排隊）的預約。
        // 找到這筆預約對應的排隊紀錄，走一般的取消排隊流程（刪排隊、取消原預約、重算順位、補位）。
        // 找不到排隊紀錄（舊資料或異常資料）時，只把仍在排隊中的預約改成已取消，避免卡住。
        public bool CancelQueueOfReservation(int reservationId, string userKey)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var queueId = connection.ExecuteScalar<int?>(
                "SELECT TOP 1 Id FROM WaitingQueue WHERE ReservationId = @ReservationId AND UserId = @UserId",
                new { ReservationId = reservationId, UserId = userKey });
            if (queueId.HasValue)
            {
                return CancelQueue(queueId.Value, userKey);
            }

            return connection.Execute(@"
                UPDATE Reservations
                SET Status = @Cancelled, CancelledAt = @Now
                WHERE Id = @Id AND UserId = @UserId AND Status = @Waiting",
                new
                {
                    Cancelled = (int)ReservationStatus.Cancelled,
                    Waiting = (int)ReservationStatus.Waiting,
                    Now = _clock.Now,
                    Id = reservationId,
                    UserId = userKey
                }) == 1;
        }

        // 管理者取消排隊時，不需要比對目前登入的使用者，
        // 但如果這筆排隊是由未來預約轉進來，仍要同步取消原始預約。
        public bool ForceCancelQueue(int queueId, int? managerUserId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var target = connection.QueryFirstOrDefault<QueueEntryTarget>(
                "SELECT EquipmentId, ReservationId FROM WaitingQueue WHERE Id = @Id",
                new { Id = queueId });

            if (target == null)
            {
                return false;
            }

            byte? equipmentId = target.EquipmentId;
            var reservationId = target.ReservationId;

            // 管理者取消排隊同樣要和補位共用設備鎖，理由同 CancelQueue。
            using var equipmentLock = EquipmentLock.Acquire(_dbManager, equipmentId.Value);

            // 和 CancelQueue 一樣，三個寫入放在同一個交易。
            // 遇到死結（錯誤 1205）時整組已還原，從頭再做一次（見 RepositorySqlHelper.WithDeadlockRetry）。
            var cancelled = RepositorySqlHelper.WithDeadlockRetry(() =>
            {
                using (var transaction = connection.BeginTransaction())
                {
                    var rowsAffected = connection.Execute("DELETE FROM WaitingQueue WHERE Id = @Id", new { Id = queueId }, transaction);
                    if (rowsAffected <= 0)
                    {
                        return false;
                    }

                    if (reservationId.HasValue)
                    {
                        connection.Execute(@"
                            UPDATE Reservations
                            SET Status = @Status,
                                CancelledAt = @CancelledAt,
                                CancelReason = @CancelReason,
                                CancelledByUserId = @CancelledByUserId
                            WHERE Id = @Id",
                            new
                            {
                                Status = (int)ReservationStatus.Cancelled,
                                CancelledAt = _clock.Now,
                                CancelReason = "管理者於後台取消排隊中的預約",
                                CancelledByUserId = managerUserId, // null 會存成資料庫的 NULL
                                Id = reservationId.Value
                            },
                            transaction);
                    }

                    RecalculateQueuePositions(connection, transaction, equipmentId.Value);
                    transaction.Commit();
                }
                return true;
            });
            if (!cancelled)
            {
                return false;
            }

            ProcessEquipmentQueue(equipmentId.Value);
            return true;
        }

        // 重算排隊順位的做法：
        // 先依加入時間抓出所有 Id，再按照順序更新成 1,2,3...
        private static void RecalculateQueuePositions(SqlConnection connection, IDbTransaction transaction, byte equipmentId)
        {
            var queueIds = connection.Query<int>(
                $"SELECT Id FROM WaitingQueue {RepositorySqlHelper.WaitingQueueByEquipmentHint} WHERE EquipmentId = @EquipmentId ORDER BY COALESCE(QueuePosition, Position), QueueTime",
                new { EquipmentId = equipmentId },
                transaction).ToList();

            for (var i = 0; i < queueIds.Count; i++)
            {
                connection.Execute(
                    "UPDATE WaitingQueue SET Position = @Position, QueuePosition = @Position WHERE Id = @Id",
                    new { Position = i + 1, Id = queueIds[i] },
                    transaction);
            }
        }

        // 這個方法只抓設備主鍵，給批次處理所有設備排隊時使用。
        private List<byte> GetAllEquipmentIds()
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Query<byte>("SELECT Id FROM Equipment ORDER BY Id").ToList();
        }

        private int GetCurrentUsers(SqlConnection connection, byte equipmentId)
        {
            return RepositorySqlHelper.GetCurrentUsers(connection, equipmentId);
        }

        private List<WaitingQueue> GetWaitingQueue(SqlConnection connection, byte equipmentId)
        {
            return connection.Query<WaitingQueue>(WaitingQueueSelectSql, new { EquipmentId = equipmentId }).ToList();
        }

        private static bool HasActiveReservationForSameEquipment(SqlConnection connection, IDbTransaction transaction, byte equipmentId, string userKey)
        {
            return connection.ExecuteScalar<int>($@"
                SELECT COUNT(*)
                FROM Reservations {RepositorySqlHelper.ReservationsByEquipmentHint}
                WHERE EquipmentId = @EquipmentId
                  AND UserId = @UserId
                  AND Status = @Status",
                new { EquipmentId = equipmentId, UserId = userKey, Status = (int)ReservationStatus.InProgress },
                transaction) > 0;
        }

        // 預約到點轉排隊後，輪到這筆資料時不要新增新預約，
        // 而是把原本那筆 Reservation 接續改成使用中。
        // 只有「仍在排隊中（Waiting）」的預約才轉成使用中；回傳是否真的有更新。
        private static bool PromoteQueuedReservationToInProgress(SqlConnection connection, IDbTransaction transaction, int reservationId, DateTime taiwanTime)
        {
            return connection.Execute(@"
                UPDATE Reservations
                SET Status = @Status,
                    StartTime = @StartTime,
                    ActualStartTime = @StartTime
                WHERE Id = @Id AND Status = @WaitingStatus",
                new
                {
                    Status = (int)ReservationStatus.InProgress,
                    StartTime = taiwanTime,
                    Id = reservationId,
                    WaitingStatus = (int)ReservationStatus.Waiting
                },
                transaction) > 0;
        }

        private void MarkQueueEntryConverted(SqlConnection connection, IDbTransaction transaction, int queueId)
        {
            connection.Execute(@"
                UPDATE WaitingQueue
                SET QueueStatus = 2,
                    ConvertedToInProgressAt = @ConvertedAt
                WHERE Id = @Id",
                new { ConvertedAt = _clock.Now, Id = queueId },
                transaction);
        }

        private static void RemoveFromQueue(SqlConnection connection, IDbTransaction transaction, int queueId)
        {
            connection.Execute("DELETE FROM WaitingQueue WHERE Id = @Id", new { Id = queueId }, transaction);
        }

        // 被補位成功的通知目前先保留成主控台輸出，
        // 後面如果你要接 Email、站內通知、WebSocket，就從這裡往外擴充。
        private static void NotifyUserPromotedFromQueue(string userId, string equipmentName)
        {
            Console.WriteLine($"通知：用戶 {userId} 已從 {equipmentName} 的排隊中晉升為使用中");
        }

        // QueueRepository 先自行補做過期清理，
        // 這樣排隊流程就不需要再回跳 LegacyReservationFlowBridge 的過期處理。
        // equipmentId 為 null：處理全部設備（ProcessAllQueues 用，之後會逐台補位）；
        // 有值：只處理這一台（ProcessEquipmentQueue 用，避免把別台改成已完成卻沒有補位）。
        private void CompleteExpiredReservations(byte? equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var expiredReservations = GetExpiredReservations(connection, equipmentId);
            if (!expiredReservations.Any())
            {
                return;
            }

            foreach (var reservation in expiredReservations)
            {
                // 只把「仍是使用中」的紀錄改成已完成，避免覆蓋使用者剛取消或已結束的紀錄。
                var updated = connection.Execute(@"
                    UPDATE Reservations
                    SET Status = @CompletedStatus, EndTime = @EndTime
                    WHERE Id = @Id AND Status = @InProgressStatus",
                    new
                    {
                        CompletedStatus = (int)ReservationStatus.Completed,
                        InProgressStatus = (int)ReservationStatus.InProgress,
                        EndTime = _clock.Now,
                        reservation.Id
                    });
                if (updated == 0)
                {
                    continue;
                }

                _equipmentStateNotifier.Notify(reservation.EquipmentId);
            }
        }

        private List<ExpiredQueueReservationInfo> GetExpiredReservations(SqlConnection connection, byte? equipmentId)
        {
            return connection.Query<ExpiredQueueReservationInfo>(@"
                SELECT r.Id, r.EquipmentId
                FROM Reservations r
                INNER JOIN Equipment e ON r.EquipmentId = e.Id
                WHERE r.Status = @Status
                  AND (@EquipmentId IS NULL OR r.EquipmentId = @EquipmentId)
                  AND DATEADD(MINUTE, e.AvailableTime, r.StartTime) <= @CurrentTime",
                new
                {
                    Status = (int)ReservationStatus.InProgress,
                    EquipmentId = equipmentId, // null 會送出資料庫的 NULL，代表全部設備
                    CurrentTime = _clock.Now
                }).ToList();
        }

        private class ExpiredQueueReservationInfo
        {
            public int Id { get; set; }
            public byte EquipmentId { get; set; }
        }

        // 取消排隊前先查出這筆排隊屬於哪台設備、是否由預約轉入（Dapper 依欄位名稱填入）。
        private class QueueEntryTarget
        {
            public byte EquipmentId { get; set; }
            public int? ReservationId { get; set; }
        }

    }
}
