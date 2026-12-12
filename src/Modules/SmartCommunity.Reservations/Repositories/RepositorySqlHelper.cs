using Dapper;
using Microsoft.Data.SqlClient;
using System.Data;

namespace SmartCommunity.Reservations
{
    // 這個 helper 用來集中 repository 之間會重複使用的小型查詢與映射。
    // 好處是：
    // 1. 避免每個 repository 都複製一份很像的 SQL
    // 2. 後面若欄位調整，只要集中改少數地方
    internal static class RepositorySqlHelper
    {
        // 交易裡查「某一台設備」的資料時用的索引提示。
        //
        // 為什麼要指定索引：設備鎖只擋同一台設備，不同設備的交易會同時進行。
        // WaitingQueue、Reservations 資料量小時，資料庫常選擇整張表掃描，掃到「另一台設備的交易剛寫入、還沒提交」的資料列就會等待；
        // 兩台互相等對方 → 死結（錯誤 1205，並行測試實測可重現）。
        // 指定以 EquipmentId 開頭的索引後，查詢只會碰到自己這台設備的資料列，不會去等別台。
        // 兩個索引都由 0001_Baseline.sql 建立；之後若改名或刪除索引，這裡要一起改。
        public const string WaitingQueueByEquipmentHint = "WITH (INDEX(IX_WaitingQueue_EquipmentId_QueueStatus_QueuePosition))";
        public const string ReservationsByEquipmentHint = "WITH (INDEX(IX_Reservations_EquipmentId_Status))";

        // 多步驟交易遇到死結被資料庫選為犧牲者（錯誤 1205）時，整組寫入已經自動還原，可以安全地從頭再做一次。
        // 索引提示已經避開最常見的情況，這裡是保底：最多做 3 次，每次之間隨機等一小段，避免兩邊又同時撞上。
        // action 裡要自己開交易、提交（每次重試都是全新的交易）。
        public static T WithDeadlockRetry<T>(Func<T> action, int maxAttempts = 3)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (SqlException ex) when (ex.Number == 1205 && attempt < maxAttempts)
                {
                    Thread.Sleep(Random.Shared.Next(20, 80));
                }
            }
        }

        // 讀設備用的 SQL。故意用 SELECT *：舊資料表若還沒有 EquipmentCategory 欄位，
        // Dapper 找不到對應欄位就不會覆寫，Equipment 會保留預設值「場館」，前台篩選不會因此失敗。
        public const string SelectEquipmentSql = "SELECT * FROM Equipment";

        // connection 可以是已開啟（其他 Repository 在同一條連線裡接著查）或未開啟（Dapper 會自己開關）。
        public static Equipment? GetEquipmentById(SqlConnection connection, byte equipmentId)
        {
            return connection.QuerySingleOrDefault<Equipment>(
                SelectEquipmentSql + " WHERE Id = @Id",
                new { Id = equipmentId });
        }

        public static int GetCurrentUsers(SqlConnection connection, byte equipmentId)
        {
            return connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = @Status",
                new { EquipmentId = equipmentId, Status = (int)ReservationStatus.InProgress });
        }

        // 這一輪把等待中的名單也收進 helper，
        // 讓像 notifier 這種非 repository 元件也能安全重用同一套查詢。
        public static List<WaitingQueue> GetWaitingQueue(SqlConnection connection, byte equipmentId)
        {
            // 只取畫面通知需要的 5 個欄位，和改寫前一致（ReservationId / QueueType / QueueStatus 不填）。
            return connection.Query<WaitingQueue>(
                "SELECT Id, EquipmentId, UserId, QueueTime, Position FROM WaitingQueue WHERE EquipmentId = @EquipmentId ORDER BY QueueTime",
                new { EquipmentId = equipmentId }).ToList();
        }

        // 開放時間判斷：立即預約與排隊補位共用，兩個流程才不會一個擋、一個放。
        // 目前只支援同一天內的開放時段；之後若有跨日營業（例如 22:00～02:00），改這裡即可。
        public static bool IsWithinOperatingHours(Equipment equipment, DateTime currentTime)
        {
            var currentTimeOfDay = currentTime.TimeOfDay;
            return currentTimeOfDay >= equipment.OpenTime && currentTimeOfDay <= equipment.CloseTime;
        }

        // 某個時段已被「未來預約」保留掉幾個名額（狀態為已預約、預約但預估要排隊）。
        // 立即預約、排隊補位、建立 / 調整未來預約都用這一份，避免各算各的。
        // excludeReservationId：調整某一筆預約時，不要把它自己算進去。
        // 已知限制：算的是「和這段時間重疊的預約筆數」，前後相接、不會同時存在的兩筆（10-11 點、11-12 點）會算成 2。
        // 結果只會偏保守（少放人、不會超賣）。之後要更精準，改成算「這段時間內同時存在的最大筆數」。
        public static int GetReservedCapacityCount(
            SqlConnection connection,
            byte equipmentId,
            DateTime reservedStartTime,
            DateTime reservedEndTime,
            int? excludeReservationId = null)
        {
            return connection.ExecuteScalar<int>(@"
                SELECT COUNT(*)
                FROM Reservations
                WHERE EquipmentId = @EquipmentId
                  AND Status IN (@ScheduledStatus, @ScheduledQueueExpectedStatus)
                  AND (@ExcludeReservationId IS NULL OR Id <> @ExcludeReservationId)
                  AND ReservedStartTime < @ReservedEndTime
                  AND ReservedEndTime > @ReservedStartTime",
                new
                {
                    EquipmentId = equipmentId,
                    ScheduledStatus = (int)ReservationStatus.Scheduled,
                    ScheduledQueueExpectedStatus = (int)ReservationStatus.ScheduledQueueExpected,
                    ExcludeReservationId = excludeReservationId, // null 會送出資料庫的 NULL
                    ReservedStartTime = reservedStartTime,
                    ReservedEndTime = reservedEndTime
                });
        }

        // 「現在開始用一次」最多還能再進幾個人：最大人數 − 使用中人數 − 這段時間被未來預約保留的名額。
        // 立即預約和排隊補位都用它判斷，所以排隊的人不會補進已經保留給預約者的名額。
        public static int GetAvailableSlotsNow(SqlConnection connection, Equipment equipment, DateTime now)
        {
            var currentUsers = GetCurrentUsers(connection, equipment.Id);
            var reserved = GetReservedCapacityCount(connection, equipment.Id, now, now.AddMinutes(equipment.AvailableTime));
            return Math.Max(0, equipment.MaxUsers - reserved - currentUsers);
        }

        // transaction：在多步驟寫入的交易裡呼叫時傳進來（例如補位），單獨寫入時不用給。
        // 把「使用時間已過、還停在使用中」的預約一次改成已完成，回傳真的有結束預約的設備編號（不重複）。
        //
        // 為什麼用一個 UPDATE：以前先查出清單、再一筆一筆更新，每筆還各通知一次畫面；
        // 現在一個指令做完，條件裡的「Status = 使用中」保證不會把剛被取消或結束的紀錄改回已完成。
        // OUTPUT INTO 暫存表：資料表有觸發器時，OUTPUT 不能直接回傳給程式，先放進暫存表再查出來。
        // equipmentId 為 null 代表全部設備（背景服務），有值只處理這一台（補位前）。
        // 背景服務與補位前的清理都用這一份（ReservationRepository、QueueRepository）。
        public static List<byte> CompleteExpiredReservations(SqlConnection connection, byte? equipmentId, DateTime now)
        {
            return connection.Query<byte>(@"
                DECLARE @Ended TABLE (EquipmentId TINYINT);

                UPDATE r
                SET r.Status = @CompletedStatus, r.EndTime = @Now
                OUTPUT inserted.EquipmentId INTO @Ended
                FROM Reservations r
                INNER JOIN Equipment e ON r.EquipmentId = e.Id
                WHERE r.Status = @InProgressStatus
                  AND (@EquipmentId IS NULL OR r.EquipmentId = @EquipmentId)
                  AND DATEADD(MINUTE, e.AvailableTime, r.StartTime) <= @Now;

                SELECT DISTINCT EquipmentId FROM @Ended;",
                new
                {
                    CompletedStatus = (int)ReservationStatus.Completed,
                    InProgressStatus = (int)ReservationStatus.InProgress,
                    EquipmentId = equipmentId, // null 會送出資料庫的 NULL，代表全部設備
                    Now = now
                }).ToList();
        }

        public static void InsertReservation(SqlConnection connection, Reservation reservation, IDbTransaction? transaction = null)
        {
            connection.Execute(
                "INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status) VALUES (@EquipmentId, @UserId, @StartTime, @ReservationTime, @Status)",
                new
                {
                    reservation.EquipmentId,
                    reservation.UserId,
                    reservation.StartTime,
                    reservation.ReservationTime,
                    Status = (int)reservation.Status // 列舉明確轉成 int，和資料表欄位型別一致
                },
                transaction);
        }

    }
}
