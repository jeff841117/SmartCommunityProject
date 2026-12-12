using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    public partial class ReservationRepository
    {
        // ── 查詢：會員自己的清單、後台全部清單、設備預約鏈 ──
        // 這裡的方法都只讀資料、不寫入（過期處理交給背景服務），畫面重新整理不會改到資料。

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
    }
}
