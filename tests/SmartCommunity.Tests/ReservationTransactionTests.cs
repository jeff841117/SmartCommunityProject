using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 多步驟寫入的交易保護測試。
    //
    // 預約轉排隊、補位、取消排隊都要連續寫好幾張表；做到一半失敗時，必須整批還原，不能留下一半的資料
    // （例如預約顯示「排隊中」卻沒有排隊紀錄，永遠不會被補位）。
    //
    // 做法：在測試資料庫暫時建一個觸發器，只要寫到使用者 tx_fail 的某一步就丟錯，模擬「第二步失敗」，
    // 再檢查第一步有沒有被一起還原。觸發器在 finally 一定刪掉，只會建在名稱以 _tests 結尾的測試資料庫。
    // 之後若新增其他多步驟寫入：照同樣方式讓中間某一步失敗，確認前面的步驟有還原。
    [Collection("Database")]
    public class ReservationTransactionTests
    {
        private const string FailUser = "tx_fail";
        private const string TriggerName = "TR_Test_TxFail";

        private static DateTime TaiwanNow => DateTime.UtcNow.AddHours(8);

        private static void Exec(string sql)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.ExecuteNonQuery();
        }

        // 在指定資料表、指定動作上建觸發器：寫到 tx_fail 的資料就丟錯。
        // condition 是觸發器裡判斷「這一筆要失敗」的條件（可用 inserted / deleted）。
        private static void CreateFailTrigger(string table, string action, string condition)
        {
            DropFailTrigger();
            Exec($@"
                CREATE TRIGGER {TriggerName} ON {table} AFTER {action} AS
                BEGIN
                    IF {condition}
                        THROW 50000, N'測試用：模擬這一步寫入失敗', 1;
                END");
        }

        private static void DropFailTrigger() =>
            Exec($"IF OBJECT_ID('{TriggerName}', 'TR') IS NOT NULL DROP TRIGGER {TriggerName};");

        private static int InsertReservation(byte equipmentId, string userId, ReservationStatus status, DateTime startTime,
            DateTime? reservedStart = null)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status, ReservedStartTime, ReservedEndTime, DurationMinutes)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, @StartTime, @StartTime, @Status, @ReservedStart, DATEADD(MINUTE, 60, @ReservedStart), 60)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.Add("@StartTime", System.Data.SqlDbType.DateTime2).Value = startTime;
            command.Parameters.AddWithValue("@Status", (int)status);
            command.Parameters.Add("@ReservedStart", System.Data.SqlDbType.DateTime2).Value = (object?)reservedStart ?? DBNull.Value;
            return (int)command.ExecuteScalar()!;
        }

        private static int InsertQueue(byte equipmentId, string userId, int position, int? reservationId = null)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO WaitingQueue (EquipmentId, UserId, QueueTime, Position, QueuePosition, ReservationId, QueueType)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, DATEADD(SECOND, @Position, SYSDATETIME()), @Position, @Position, @ReservationId, @QueueType)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@Position", position);
            command.Parameters.AddWithValue("@ReservationId", (object?)reservationId ?? DBNull.Value);
            command.Parameters.AddWithValue("@QueueType", reservationId.HasValue ? 2 : 1);
            return (int)command.ExecuteScalar()!;
        }

        private static int StatusOf(int reservationId)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT Status FROM Reservations WHERE Id = @Id", connection);
            command.Parameters.AddWithValue("@Id", reservationId);
            return (int)command.ExecuteScalar()!;
        }

        private static int QueueCountOf(byte equipmentId, string userId) =>
            TestDatabase.Scalar($"SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = '{userId}'", equipmentId);

        private static int ReservationCountOf(byte equipmentId, string userId, ReservationStatus status) =>
            TestDatabase.Scalar($"SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = '{userId}' AND Status = {(int)status}", equipmentId);

        [Fact]
        public void 預約到點轉排隊_加入排隊失敗時_預約狀態一起還原()
        {
            // 設備已滿，tx_fail 的預約到點要轉排隊；寫入排隊紀錄這一步失敗。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "tx_busy", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-5));
            var due = InsertReservation(equipmentId, FailUser, ReservationStatus.Scheduled, TaiwanNow.AddMinutes(-1), reservedStart: TaiwanNow.AddMinutes(-1));

            try
            {
                CreateFailTrigger("WaitingQueue", "INSERT", $"EXISTS (SELECT 1 FROM inserted WHERE UserId = '{FailUser}')");
                reservations.AutoCompleteExpiredReservations();
            }
            finally
            {
                DropFailTrigger();
            }

            // 不可以變成「排隊中卻沒有排隊紀錄」：狀態維持已預約，下一輪背景服務會再試一次。
            Assert.Equal((int)ReservationStatus.Scheduled, StatusOf(due));
            Assert.Equal(0, QueueCountOf(equipmentId, FailUser));
        }

        [Fact]
        public void 補位_移除排隊紀錄失敗時_不會多出一筆使用中預約()
        {
            // 設備是空的，tx_fail 在排隊；補位時「刪除排隊紀錄」這一步失敗。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (_, queues) = TestDatabase.CreateRepositories();
            InsertQueue(equipmentId, FailUser, 1);

            try
            {
                CreateFailTrigger("WaitingQueue", "DELETE", $"EXISTS (SELECT 1 FROM deleted WHERE UserId = '{FailUser}')");
                queues.ProcessEquipmentQueue(equipmentId);
            }
            finally
            {
                DropFailTrigger();
            }

            // 不可以「已經在用、卻還在排隊」：新增的使用中預約要一起還原，排隊紀錄還在。
            Assert.Equal(0, ReservationCountOf(equipmentId, FailUser, ReservationStatus.InProgress));
            Assert.Equal(1, QueueCountOf(equipmentId, FailUser));
        }

        [Fact]
        public void 取消排隊_取消原預約失敗時_排隊紀錄還在()
        {
            // tx_fail 的預約到點轉成排隊中；取消排隊時「把原預約改成已取消」這一步失敗。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (_, queues) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "tx_busy", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-5));
            var waiting = InsertReservation(equipmentId, FailUser, ReservationStatus.Waiting, TaiwanNow.AddMinutes(-2), reservedStart: TaiwanNow.AddMinutes(-2));
            var queueId = InsertQueue(equipmentId, FailUser, 1, reservationId: waiting);

            Exception? error;
            try
            {
                CreateFailTrigger("Reservations", "UPDATE", $"EXISTS (SELECT 1 FROM inserted WHERE UserId = '{FailUser}' AND Status = {(int)ReservationStatus.Cancelled})");
                error = Record.Exception(() => queues.CancelQueue(queueId, FailUser));
            }
            finally
            {
                DropFailTrigger();
            }

            // 失敗要讓呼叫端知道（Controller 會回「系統錯誤」），而且不可以只刪掉排隊、預約卻還是排隊中。
            Assert.NotNull(error);
            Assert.Equal((int)ReservationStatus.Waiting, StatusOf(waiting));
            Assert.Equal(1, QueueCountOf(equipmentId, FailUser));
        }

        [Fact]
        public void 管理者取消排隊_取消原預約失敗時_排隊紀錄還在()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (_, queues) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "tx_busy", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-5));
            var waiting = InsertReservation(equipmentId, FailUser, ReservationStatus.Waiting, TaiwanNow.AddMinutes(-2), reservedStart: TaiwanNow.AddMinutes(-2));
            var queueId = InsertQueue(equipmentId, FailUser, 1, reservationId: waiting);

            Exception? error;
            try
            {
                CreateFailTrigger("Reservations", "UPDATE", $"EXISTS (SELECT 1 FROM inserted WHERE UserId = '{FailUser}' AND Status = {(int)ReservationStatus.Cancelled})");
                error = Record.Exception(() => queues.ForceCancelQueue(queueId, null));
            }
            finally
            {
                DropFailTrigger();
            }

            Assert.NotNull(error);
            Assert.Equal((int)ReservationStatus.Waiting, StatusOf(waiting));
            Assert.Equal(1, QueueCountOf(equipmentId, FailUser));
        }

        // 第二台測試設備（名稱以「並行測試設備」開頭，ResetAndCreateEquipment 下次會一起清掉）。
        private static byte CreateSecondEquipment()
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Equipment (equipmentName, maxUsers, availableTime, openTime, closeTime, IsEnabled, EquipmentCategory)
                OUTPUT INSERTED.id
                VALUES (N'並行測試設備2', 1, 60, '00:00:00', '23:59:59', 1, N'場館');", connection);
            return Convert.ToByte(command.ExecuteScalar());
        }

        [Fact]
        public async Task 兩台設備同時取消排隊_不會因為資料庫死結而失敗()
        {
            // 設備鎖只擋同一台；不同設備的取消排隊交易同時掃描 WaitingQueue 時，可能互相等對方的資料列而死結（錯誤 1205）。
            // 每台各有 4 位排隊者（設備都滿，不會補位），8 個取消同時進行，重複 20 輪，全部都要成功。
            for (var round = 0; round < 20; round++)
            {
                var first = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
                var second = CreateSecondEquipment();
                var targets = new List<(int QueueId, string UserId)>();
                foreach (var equipmentId in new[] { first, second })
                {
                    InsertReservation(equipmentId, $"tx_busy{equipmentId}", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-5));
                    for (var i = 1; i <= 4; i++)
                    {
                        var userId = $"tx_q{equipmentId}_{i}";
                        var waiting = InsertReservation(equipmentId, userId, ReservationStatus.Waiting, TaiwanNow.AddMinutes(-2), reservedStart: TaiwanNow.AddMinutes(-2));
                        targets.Add((InsertQueue(equipmentId, userId, i, reservationId: waiting), userId));
                    }
                }

                var results = await TestDatabase.RunConcurrently(targets.Count, index =>
                {
                    var (_, queues) = TestDatabase.CreateRepositories();
                    try
                    {
                        return queues.CancelQueue(targets[index].QueueId, targets[index].UserId) ? "ok" : "false";
                    }
                    catch (Exception ex)
                    {
                        return ex.Message;
                    }
                });

                Assert.All(results, result => Assert.Equal("ok", result));
                Assert.Equal(0, TestDatabase.Scalar("SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId", first));
                Assert.Equal(0, TestDatabase.Scalar("SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId", second));
            }
        }

        [Fact]
        public void 交易保護不影響正常流程_到點轉排隊與補位照常完成()
        {
            // 對照組：沒有觸發器時，轉排隊、補位、通知畫面都照常完成（通知在提交後才讀資料，不會被自己的交易卡住）。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var busy = InsertReservation(equipmentId, "tx_busy", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-5));
            var due = InsertReservation(equipmentId, "tx_due", ReservationStatus.Scheduled, TaiwanNow.AddMinutes(-1), reservedStart: TaiwanNow.AddMinutes(-1));

            reservations.AutoCompleteExpiredReservations();
            Assert.Equal((int)ReservationStatus.Waiting, StatusOf(due));
            Assert.Equal(1, QueueCountOf(equipmentId, "tx_due"));

            Assert.True(reservations.EndUsage(busy, "tx_busy"));
            Assert.Equal((int)ReservationStatus.InProgress, StatusOf(due));
            Assert.Equal(0, QueueCountOf(equipmentId, "tx_due"));
        }
    }
}
