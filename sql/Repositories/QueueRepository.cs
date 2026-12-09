using Microsoft.Data.SqlClient;
using sql.Models;
using sql.Services;

namespace sql.Repositories
{
    // QueueRepository 專門處理排隊資料表的讀寫。
    // 目標是讓 Service 不需要直接碰 SQL。
    public class QueueRepository
    {
        private readonly DBmanager _dbManager;
        private readonly EquipmentStateNotifier _equipmentStateNotifier;

        public QueueRepository(
            DBmanager dbManager,
            EquipmentStateNotifier equipmentStateNotifier)
        {
            _dbManager = dbManager;
            _equipmentStateNotifier = equipmentStateNotifier;
        }

        public void ProcessAllQueues()
        {
            // 先統一補做一次過期處理，避免排隊判斷拿到舊的使用中資料。
            CompleteExpiredReservations();

            foreach (var equipmentId in GetAllEquipmentIds())
            {
                ProcessEquipmentQueue(equipmentId);
            }
        }

        public void ProcessEquipmentQueue(byte equipmentId)
        {
            try
            {
                CompleteExpiredReservations();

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

                // 這裡的核心想法很簡單：
                // 只要設備還有空位，而且還有人在排隊，就持續把最前面的人補上去。
                var currentUsers = GetCurrentUsers(connection, equipmentId);
                var waitingList = GetWaitingQueue(connection, equipmentId);

                while (currentUsers < equipment.MaxUsers && waitingList.Count > 0)
                {
                    var nextInQueue = waitingList[0];
                    var promoted = false;

                    // 補位前先再確認一次，避免排隊者其實已經有相同設備的使用中預約。
                    if (!HasActiveReservationForSameEquipment(connection, equipmentId, nextInQueue.UserId))
                    {
                        var taiwanTime = RepositorySqlHelper.GetTaiwanTime();

                        if (nextInQueue.ReservationId.HasValue && nextInQueue.ReservationId.Value > 0)
                        {
                            // 原本那筆預約如果已被取消，更新會影響 0 筆：這時不算補位成功，名額留給下一位。
                            promoted = PromoteQueuedReservationToInProgress(connection, nextInQueue.ReservationId.Value, taiwanTime);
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

                            InsertReservation(connection, reservation);
                            promoted = true;
                        }

                        if (promoted)
                        {
                            currentUsers++;
                        }
                    }

                    MarkQueueEntryConverted(connection, nextInQueue.Id);
                    RemoveFromQueue(connection, nextInQueue.Id);
                    RecalculateQueuePositions(connection, equipmentId);
                    waitingList = GetWaitingQueue(connection, equipmentId);

                    // 新手可以把這裡想成「同步畫面狀態」：
                    // 先把資料庫補位完成，再通知觀察者更新目前人數與排隊資訊。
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
                Console.WriteLine($"設備 {equipmentId} 正由其他請求處理排隊，略過本次補位");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"處理設備 {equipmentId} 排隊時發生錯誤: {ex.Message}");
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

            using var checkCmd = new SqlCommand(
                "SELECT EquipmentId, ReservationId FROM WaitingQueue WHERE Id = @Id AND UserId = @UserId",
                connection);
            checkCmd.Parameters.AddWithValue("@Id", queueId);
            checkCmd.Parameters.AddWithValue("@UserId", userKey);

            byte? equipmentId = null;
            int? reservationId = null;
            using (var reader = checkCmd.ExecuteReader())
            {
                if (!reader.Read())
                {
                    return false;
                }

                equipmentId = reader.GetByte(reader.GetOrdinal("EquipmentId"));
                reservationId = reader.IsDBNull(reader.GetOrdinal("ReservationId"))
                    ? null
                    : reader.GetInt32(reader.GetOrdinal("ReservationId"));
            }

            if (!equipmentId.HasValue)
            {
                return false;
            }

            // 取消排隊要和補位共用設備鎖：
            // 否則補位流程可能已經讀到這位排隊者，取消後仍替他建立一筆使用中預約；
            // 重算順位也可能和新加入排隊的「COUNT + 1」撞號。
            // 後面的 DELETE 帶著 Id 條件，若等鎖期間已被補位移除，會影響 0 筆並回傳 false。
            using var equipmentLock = EquipmentLock.Acquire(_dbManager, equipmentId.Value);

            using var deleteCmd = new SqlCommand(
                "DELETE FROM WaitingQueue WHERE Id = @Id AND UserId = @UserId",
                connection);
            deleteCmd.Parameters.AddWithValue("@Id", queueId);
            deleteCmd.Parameters.AddWithValue("@UserId", userKey);

            var rowsAffected = deleteCmd.ExecuteNonQuery();
            if (rowsAffected <= 0)
            {
                return false;
            }

            // 如果這筆排隊其實是由未來預約轉進來，
            // 使用者取消排隊時，也要同步把原本的 Reservation 改成取消。
            if (reservationId.HasValue)
            {
                using var cancelReservationCmd = new SqlCommand(@"
                    UPDATE Reservations
                    SET Status = @Status,
                        CancelledAt = @CancelledAt
                    WHERE Id = @Id", connection);
                cancelReservationCmd.Parameters.AddWithValue("@Status", (int)ReservationStatus.Cancelled);
                cancelReservationCmd.Parameters.AddWithValue("@CancelledAt", RepositorySqlHelper.GetTaiwanTime());
                cancelReservationCmd.Parameters.AddWithValue("@Id", reservationId.Value);
                cancelReservationCmd.ExecuteNonQuery();
            }

            // 新手可以把這裡想成：有人離隊後，後面的人順位要往前補。
            RecalculateQueuePositions(connection, equipmentId.Value);

            // 排序更新完後，再檢查這個設備是否有人可以立即補上。
            ProcessEquipmentQueue(equipmentId.Value);
            return true;
        }

        // 管理者取消排隊時，不需要比對目前登入的使用者，
        // 但如果這筆排隊是由未來預約轉進來，仍要同步取消原始預約。
        public bool ForceCancelQueue(int queueId, int? managerUserId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            using var checkCmd = new SqlCommand(
                "SELECT EquipmentId, ReservationId FROM WaitingQueue WHERE Id = @Id",
                connection);
            checkCmd.Parameters.AddWithValue("@Id", queueId);

            byte? equipmentId = null;
            int? reservationId = null;
            using (var reader = checkCmd.ExecuteReader())
            {
                if (!reader.Read())
                {
                    return false;
                }

                equipmentId = reader.GetByte(reader.GetOrdinal("EquipmentId"));
                reservationId = reader.IsDBNull(reader.GetOrdinal("ReservationId"))
                    ? null
                    : reader.GetInt32(reader.GetOrdinal("ReservationId"));
            }

            if (!equipmentId.HasValue)
            {
                return false;
            }

            // 管理者取消排隊同樣要和補位共用設備鎖，理由同 CancelQueue。
            using var equipmentLock = EquipmentLock.Acquire(_dbManager, equipmentId.Value);

            using var deleteCmd = new SqlCommand(
                "DELETE FROM WaitingQueue WHERE Id = @Id",
                connection);
            deleteCmd.Parameters.AddWithValue("@Id", queueId);

            var rowsAffected = deleteCmd.ExecuteNonQuery();
            if (rowsAffected <= 0)
            {
                return false;
            }

            if (reservationId.HasValue)
            {
                using var cancelReservationCmd = new SqlCommand(@"
                    UPDATE Reservations
                    SET Status = @Status,
                        CancelledAt = @CancelledAt,
                        CancelReason = @CancelReason,
                        CancelledByUserId = @CancelledByUserId
                    WHERE Id = @Id", connection);
                cancelReservationCmd.Parameters.AddWithValue("@Status", (int)ReservationStatus.Cancelled);
                cancelReservationCmd.Parameters.AddWithValue("@CancelledAt", RepositorySqlHelper.GetTaiwanTime());
                cancelReservationCmd.Parameters.AddWithValue("@CancelReason", "管理者於後台取消排隊中的預約");
                cancelReservationCmd.Parameters.AddWithValue("@CancelledByUserId", managerUserId.HasValue ? (object)managerUserId.Value : DBNull.Value);
                cancelReservationCmd.Parameters.AddWithValue("@Id", reservationId.Value);
                cancelReservationCmd.ExecuteNonQuery();
            }

            RecalculateQueuePositions(connection, equipmentId.Value);
            ProcessEquipmentQueue(equipmentId.Value);
            return true;
        }

        // 重算排隊順位的做法：
        // 先依加入時間抓出所有 Id，再按照順序更新成 1,2,3...
        private static void RecalculateQueuePositions(SqlConnection connection, byte equipmentId)
        {
            using var selectCmd = new SqlCommand(
                "SELECT Id FROM WaitingQueue WHERE EquipmentId = @EquipmentId ORDER BY COALESCE(QueuePosition, Position), QueueTime",
                connection);
            selectCmd.Parameters.AddWithValue("@EquipmentId", equipmentId);

            var queueIds = new List<int>();
            using (var reader = selectCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    queueIds.Add(reader.GetInt32(0));
                }
            }

            for (var i = 0; i < queueIds.Count; i++)
            {
                using var updateCmd = new SqlCommand(
                    "UPDATE WaitingQueue SET Position = @Position, QueuePosition = @QueuePosition WHERE Id = @Id",
                    connection);
                updateCmd.Parameters.AddWithValue("@Position", i + 1);
                updateCmd.Parameters.AddWithValue("@QueuePosition", i + 1);
                updateCmd.Parameters.AddWithValue("@Id", queueIds[i]);
                updateCmd.ExecuteNonQuery();
            }
        }

        // 這個方法只抓設備主鍵，給批次處理所有設備排隊時使用。
        private List<byte> GetAllEquipmentIds()
        {
            var equipmentIds = new List<byte>();

            using var connection = _dbManager.CreateConnection();
            using var cmd = new SqlCommand("SELECT Id FROM Equipment ORDER BY Id", connection);
            connection.Open();

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                equipmentIds.Add(reader.GetByte(0));
            }

            return equipmentIds;
        }

        private int GetCurrentUsers(SqlConnection connection, byte equipmentId)
        {
            return RepositorySqlHelper.GetCurrentUsers(connection, equipmentId);
        }

        private List<WaitingQueue> GetWaitingQueue(SqlConnection connection, byte equipmentId)
        {
            var queue = new List<WaitingQueue>();

            using var cmd = new SqlCommand(
                "SELECT * FROM WaitingQueue WHERE EquipmentId = @EquipmentId ORDER BY COALESCE(QueuePosition, Position), QueueTime",
                connection);
            cmd.Parameters.AddWithValue("@EquipmentId", equipmentId);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                queue.Add(new WaitingQueue
                {
                    Id = reader.GetInt32(reader.GetOrdinal("Id")),
                    EquipmentId = reader.GetByte(reader.GetOrdinal("EquipmentId")),
                    UserId = reader.GetString(reader.GetOrdinal("UserId")),
                    QueueTime = reader.GetDateTime(reader.GetOrdinal("QueueTime")),
                    Position = reader.GetInt32(reader.GetOrdinal("Position")),
                    ReservationId = reader.IsDBNull(reader.GetOrdinal("ReservationId"))
                        ? null
                        : reader.GetInt32(reader.GetOrdinal("ReservationId")),
                    QueueType = reader.IsDBNull(reader.GetOrdinal("QueueType"))
                        ? 1
                        : reader.GetInt32(reader.GetOrdinal("QueueType")),
                    QueueStatus = reader.IsDBNull(reader.GetOrdinal("QueueStatus"))
                        ? 1
                        : reader.GetInt32(reader.GetOrdinal("QueueStatus"))
                });
            }

            return queue;
        }

        private bool HasActiveReservationForSameEquipment(SqlConnection connection, byte equipmentId, string userKey)
        {
            using var cmd = new SqlCommand(@"
                SELECT COUNT(*)
                FROM Reservations
                WHERE EquipmentId = @EquipmentId
                  AND UserId = @UserId
                  AND Status = @Status", connection);
            cmd.Parameters.AddWithValue("@EquipmentId", equipmentId);
            cmd.Parameters.AddWithValue("@UserId", userKey);
            cmd.Parameters.AddWithValue("@Status", (int)ReservationStatus.InProgress);

            return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
        }

        private void InsertReservation(SqlConnection connection, Reservation reservation)
        {
            RepositorySqlHelper.InsertReservation(connection, reservation);
        }

        // 預約到點轉排隊後，輪到這筆資料時不要新增新預約，
        // 而是把原本那筆 Reservation 接續改成使用中。
        // 只有「仍在排隊中（Waiting）」的預約才轉成使用中；回傳是否真的有更新。
        private static bool PromoteQueuedReservationToInProgress(SqlConnection connection, int reservationId, DateTime taiwanTime)
        {
            using var cmd = new SqlCommand(@"
                UPDATE Reservations
                SET Status = @Status,
                    StartTime = @StartTime,
                    ActualStartTime = @ActualStartTime
                WHERE Id = @Id AND Status = @WaitingStatus", connection);
            cmd.Parameters.AddWithValue("@Status", (int)ReservationStatus.InProgress);
            cmd.Parameters.AddWithValue("@StartTime", taiwanTime);
            cmd.Parameters.AddWithValue("@ActualStartTime", taiwanTime);
            cmd.Parameters.AddWithValue("@Id", reservationId);
            cmd.Parameters.AddWithValue("@WaitingStatus", (int)ReservationStatus.Waiting);
            return cmd.ExecuteNonQuery() > 0;
        }

        private static void MarkQueueEntryConverted(SqlConnection connection, int queueId)
        {
            using var cmd = new SqlCommand(@"
                UPDATE WaitingQueue
                SET QueueStatus = 2,
                    ConvertedToInProgressAt = @ConvertedAt
                WHERE Id = @Id", connection);
            cmd.Parameters.AddWithValue("@ConvertedAt", RepositorySqlHelper.GetTaiwanTime());
            cmd.Parameters.AddWithValue("@Id", queueId);
            cmd.ExecuteNonQuery();
        }

        private static void RemoveFromQueue(SqlConnection connection, int queueId)
        {
            using var cmd = new SqlCommand("DELETE FROM WaitingQueue WHERE Id = @Id", connection);
            cmd.Parameters.AddWithValue("@Id", queueId);
            cmd.ExecuteNonQuery();
        }

        // 被補位成功的通知目前先保留成主控台輸出，
        // 後面如果你要接 Email、站內通知、WebSocket，就從這裡往外擴充。
        private static void NotifyUserPromotedFromQueue(string userId, string equipmentName)
        {
            Console.WriteLine($"通知：用戶 {userId} 已從 {equipmentName} 的排隊中晉升為使用中");
        }

        // QueueRepository 先自行補做過期清理，
        // 這樣排隊流程就不需要再回跳 LegacyReservationFlowBridge 的過期處理。
        private void CompleteExpiredReservations()
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();

            var expiredReservations = GetExpiredReservations(connection);
            if (!expiredReservations.Any())
            {
                return;
            }

            foreach (var reservation in expiredReservations)
            {
                // 只把「仍是使用中」的紀錄改成已完成，避免覆蓋使用者剛取消或已結束的紀錄。
                using var updateCmd = new SqlCommand(@"
                    UPDATE Reservations
                    SET Status = @CompletedStatus, EndTime = @EndTime
                    WHERE Id = @Id AND Status = @InProgressStatus", connection);
                updateCmd.Parameters.AddWithValue("@CompletedStatus", (int)ReservationStatus.Completed);
                updateCmd.Parameters.AddWithValue("@InProgressStatus", (int)ReservationStatus.InProgress);
                updateCmd.Parameters.AddWithValue("@EndTime", RepositorySqlHelper.GetTaiwanTime());
                updateCmd.Parameters.AddWithValue("@Id", reservation.Id);
                if (updateCmd.ExecuteNonQuery() == 0)
                {
                    continue;
                }

                _equipmentStateNotifier.Notify(reservation.EquipmentId);
            }
        }

        private static List<ExpiredQueueReservationInfo> GetExpiredReservations(SqlConnection connection)
        {
            var expiredReservations = new List<ExpiredQueueReservationInfo>();

            using var selectCmd = new SqlCommand(@"
                SELECT r.Id, r.EquipmentId
                FROM Reservations r
                INNER JOIN Equipment e ON r.EquipmentId = e.Id
                WHERE r.Status = @Status
                  AND DATEADD(MINUTE, e.AvailableTime, r.StartTime) <= @CurrentTime", connection);
            selectCmd.Parameters.AddWithValue("@Status", (int)ReservationStatus.InProgress);
            selectCmd.Parameters.AddWithValue("@CurrentTime", RepositorySqlHelper.GetTaiwanTime());

            using var reader = selectCmd.ExecuteReader();
            while (reader.Read())
            {
                expiredReservations.Add(new ExpiredQueueReservationInfo
                {
                    Id = reader.GetInt32(reader.GetOrdinal("Id")),
                    EquipmentId = reader.GetByte(reader.GetOrdinal("EquipmentId"))
                });
            }

            return expiredReservations;
        }

        private class ExpiredQueueReservationInfo
        {
            public int Id { get; set; }
            public byte EquipmentId { get; set; }
        }

    }
}
