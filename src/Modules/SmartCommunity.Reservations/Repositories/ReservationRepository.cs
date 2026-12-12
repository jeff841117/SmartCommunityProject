using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;

namespace SmartCommunity.Reservations
{
    // Repository 層的工作很單純：專心跟資料庫溝通。
    // 這樣 Service 不需要知道 SQL 長什麼樣子，分工會更清楚。
    //
    // 檔案分工（同一個類別用 partial 拆成多個檔案，對外方法與建構子都不變）：
    //   ReservationRepository.cs            欄位、建構子、多處共用的小方法（新增預約、加入排隊、未來預約風險估算）
    //   ReservationRepository.Create.cs     建立預約（立即預約、未來預約）
    //   ReservationRepository.Cancel.cs     取消與結束使用（會員、管理員）
    //   ReservationRepository.Reschedule.cs 管理員改期與改期預覽
    //   ReservationRepository.Background.cs 背景流轉（過期結束、到點開始或排隊）
    //   ReservationRepository.Queries.cs    只讀的查詢（各種清單、設備預約鏈）；GetEquipmentById、GetCurrentUsers 這類共用的只讀查詢也放這裡
    // 為什麼用 partial 而不是拆成多個類別：這些方法共用同一組相依物件（資料庫、時鐘、補位協調器），
    // 拆成多個類別要改 DI 註冊與所有呼叫端，對閱讀的幫助卻差不多；之後某一塊變大、需要獨立測試時，
    // 再把那一個檔案抽成自己的類別即可。新增方法時，放進職責相符的檔案。
    public partial class ReservationRepository
    {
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
    }
}
