using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 排隊（WaitingQueue）讀寫與補位流程的測試。
    // 用途：QueueRepository 改用 Dapper 時，確認排序、NULL 欄位預設值、取消排隊、管理者取消、
    // 補位的每一種分支（原預約已取消、已在使用中、預約轉使用中、新建使用中）與過期清理都和原本一樣。
    // 資料直接用 SQL 寫入，才能精準做出各種情境；並行安全另有 ReservationConcurrencyTests / EquipmentLockTests。
    // 之後若補位規則有變：在 補位_各種分支 補一位對應情境的排隊者，再加斷言。
    [Collection("Database")]
    public class QueueRepositoryTests
    {
        private static DateTime TaiwanNow => DateTime.UtcNow.AddHours(8);

        private static int InsertReservation(byte equipmentId, string userId, ReservationStatus status, DateTime startTime)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, @StartTime, @StartTime, @Status)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@StartTime", startTime);
            command.Parameters.AddWithValue("@Status", (int)status);
            return (int)command.ExecuteScalar()!;
        }

        private static int InsertQueue(byte equipmentId, string userId, DateTime queueTime, int position,
            int? queuePosition = null, int? reservationId = null, int? queueType = null, int? queueStatus = null)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO WaitingQueue (EquipmentId, UserId, QueueTime, Position, QueuePosition, ReservationId, QueueType, QueueStatus)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, @QueueTime, @Position, @QueuePosition, @ReservationId, @QueueType, @QueueStatus)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@QueueTime", queueTime);
            command.Parameters.AddWithValue("@Position", position);
            command.Parameters.AddWithValue("@QueuePosition", (object?)queuePosition ?? DBNull.Value);
            command.Parameters.AddWithValue("@ReservationId", (object?)reservationId ?? DBNull.Value);
            command.Parameters.AddWithValue("@QueueType", (object?)queueType ?? DBNull.Value);
            command.Parameters.AddWithValue("@QueueStatus", (object?)queueStatus ?? DBNull.Value);
            return (int)command.ExecuteScalar()!;
        }

        private static object? Value(string sql, int id)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Id", id);
            var value = command.ExecuteScalar();
            return value == DBNull.Value ? null : value;
        }

        private static int ReservationStatusOf(int reservationId) =>
            (int)Value("SELECT Status FROM Reservations WHERE Id = @Id", reservationId)!;

        private static int InProgressCount(byte equipmentId) =>
            TestDatabase.Scalar("SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = 1", equipmentId);

        private static List<(string UserId, int Position, int? QueuePosition)> QueueRows(byte equipmentId)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(
                "SELECT UserId, Position, QueuePosition FROM WaitingQueue WHERE EquipmentId = @EquipmentId ORDER BY Position", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            using var reader = command.ExecuteReader();
            var rows = new List<(string, int, int?)>();
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt32(2)));
            }
            return rows;
        }

        [Fact]
        public void 排隊清單_依順位與加入時間排序且NULL欄位有預設值()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            var (_, queues) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "q_busy", ReservationStatus.InProgress, TaiwanNow);
            var now = TaiwanNow;
            var waitingReservation = InsertReservation(equipmentId, "q_c", ReservationStatus.Waiting, now);

            // 排序依 COALESCE(QueuePosition, Position)、再依 QueueTime。
            InsertQueue(equipmentId, "q_a", now, position: 2);
            InsertQueue(equipmentId, "q_b", now.AddSeconds(1), position: 9, queuePosition: 1);
            InsertQueue(equipmentId, "q_c", now.AddSeconds(-1), position: 2, reservationId: waitingReservation, queueType: 2, queueStatus: 1);

            var list = queues.GetWaitingQueue(equipmentId);

            Assert.Equal(new[] { "q_b", "q_c", "q_a" }, list.Select(q => q.UserId));

            var a = list.Single(q => q.UserId == "q_a");
            Assert.True(a.Id > 0);
            Assert.Equal(equipmentId, a.EquipmentId);
            Assert.Equal(2, a.Position);
            Assert.Null(a.ReservationId);
            Assert.Equal(1, a.QueueType);   // NULL 視為 1（一般即時排隊）
            Assert.Equal(1, a.QueueStatus); // NULL 視為 1（排隊中）
            // 測試寫入時參數走 datetime（精度約 3.33 毫秒），所以容許 5 毫秒誤差。
            Assert.Equal(now, a.QueueTime, TimeSpan.FromMilliseconds(5));

            var c = list.Single(q => q.UserId == "q_c");
            Assert.Equal(waitingReservation, c.ReservationId);
            Assert.Equal(2, c.QueueType);

            Assert.Equal(1, queues.GetCurrentUsers(equipmentId));
        }

        [Fact]
        public void 使用者取消排隊_只能取消自己的_並同步取消原預約與重算順位()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            var (_, queues) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "q_busy", ReservationStatus.InProgress, TaiwanNow);
            var now = TaiwanNow;
            var linkedReservation = InsertReservation(equipmentId, "q_b", ReservationStatus.Waiting, now);
            InsertQueue(equipmentId, "q_a", now, position: 1, queuePosition: 1);
            var queueB = InsertQueue(equipmentId, "q_b", now.AddSeconds(1), position: 2, queuePosition: 2, reservationId: linkedReservation, queueType: 2);
            InsertQueue(equipmentId, "q_c", now.AddSeconds(2), position: 3, queuePosition: 3);

            // 不是自己的排隊：取消失敗，資料不變。
            Assert.False(queues.CancelQueue(queueB, "q_a"));
            Assert.False(queues.CancelQueue(-1, "q_b"));
            Assert.Equal(3, QueueRows(equipmentId).Count);

            Assert.True(queues.CancelQueue(queueB, "q_b"));

            // 原預約改成已取消並記錄時間。
            Assert.Equal((int)ReservationStatus.Cancelled, ReservationStatusOf(linkedReservation));
            Assert.NotNull(Value("SELECT CancelledAt FROM Reservations WHERE Id = @Id", linkedReservation));

            // 後面的人往前補：Position 與 QueuePosition 都重算成 1、2。
            Assert.Equal(new List<(string, int, int?)> { ("q_a", 1, 1), ("q_c", 2, 2) }, QueueRows(equipmentId));

            // 設備仍是滿的，不會補位。
            Assert.Equal(1, InProgressCount(equipmentId));
        }

        [Fact]
        public void 管理者取消排隊_記錄取消原因與操作者()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            var (_, queues) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "q_busy", ReservationStatus.InProgress, TaiwanNow);
            var now = TaiwanNow;
            var reservationA = InsertReservation(equipmentId, "q_a", ReservationStatus.Waiting, now);
            var reservationB = InsertReservation(equipmentId, "q_b", ReservationStatus.Waiting, now);
            var queueA = InsertQueue(equipmentId, "q_a", now, position: 1, reservationId: reservationA);
            var queueB = InsertQueue(equipmentId, "q_b", now.AddSeconds(1), position: 2, reservationId: reservationB);
            InsertQueue(equipmentId, "q_c", now.AddSeconds(2), position: 3);

            Assert.False(queues.ForceCancelQueue(-1, 77));

            Assert.True(queues.ForceCancelQueue(queueA, 77));
            Assert.Equal((int)ReservationStatus.Cancelled, ReservationStatusOf(reservationA));
            Assert.Equal("管理者於後台取消排隊中的預約", Value("SELECT CancelReason FROM Reservations WHERE Id = @Id", reservationA));
            Assert.Equal(77, Value("SELECT CancelledByUserId FROM Reservations WHERE Id = @Id", reservationA));
            Assert.NotNull(Value("SELECT CancelledAt FROM Reservations WHERE Id = @Id", reservationA));

            // 沒有操作者編號時存 NULL。
            Assert.True(queues.ForceCancelQueue(queueB, null));
            Assert.Null(Value("SELECT CancelledByUserId FROM Reservations WHERE Id = @Id", reservationB));

            Assert.Equal(new List<(string, int, int?)> { ("q_c", 1, 1) }, QueueRows(equipmentId));
        }

        [Fact]
        public void 補位_各種分支都照規則處理()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 3);
            var (_, queues) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "q_busy", ReservationStatus.InProgress, TaiwanNow);
            var now = TaiwanNow;

            // 1. 原預約已被取消：不算補位成功，名額留給下一位，排隊紀錄移除。
            var cancelledReservation = InsertReservation(equipmentId, "q_d", ReservationStatus.Cancelled, now);
            InsertQueue(equipmentId, "q_d", now, position: 1, reservationId: cancelledReservation, queueType: 2);
            // 2. 已經在使用同一台設備：跳過並移除。
            InsertQueue(equipmentId, "q_busy", now.AddSeconds(1), position: 2);
            // 3. 預約到點轉排隊：把原預約改成使用中。
            var waitingReservation = InsertReservation(equipmentId, "q_f", ReservationStatus.Waiting, now);
            InsertQueue(equipmentId, "q_f", now.AddSeconds(2), position: 3, reservationId: waitingReservation, queueType: 2);
            // 4. 一般排隊：新增一筆使用中預約。
            InsertQueue(equipmentId, "q_g", now.AddSeconds(3), position: 4);
            // 5. 名額已滿：繼續排隊，順位變成第 1。
            InsertQueue(equipmentId, "q_h", now.AddSeconds(4), position: 5);

            queues.ProcessEquipmentQueue(equipmentId);

            Assert.Equal(3, InProgressCount(equipmentId));
            Assert.Equal((int)ReservationStatus.Cancelled, ReservationStatusOf(cancelledReservation));
            Assert.Equal(0, TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = 'q_d' AND Status = 1", equipmentId));
            Assert.Equal(1, TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = 'q_busy'", equipmentId));

            Assert.Equal((int)ReservationStatus.InProgress, ReservationStatusOf(waitingReservation));
            Assert.NotNull(Value("SELECT ActualStartTime FROM Reservations WHERE Id = @Id", waitingReservation));
            Assert.Equal(1, TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = 'q_f'", equipmentId));

            Assert.Equal(1, TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = 'q_g' AND Status = 1", equipmentId));

            Assert.Equal(new List<(string, int, int?)> { ("q_h", 1, 1) }, QueueRows(equipmentId));
        }

        [Fact]
        public void 使用時間已過_自動結束並讓排隊的人補上()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (_, queues) = TestDatabase.CreateRepositories();
            var expired = InsertReservation(equipmentId, "q_old", ReservationStatus.InProgress, TaiwanNow.AddHours(-2));
            InsertQueue(equipmentId, "q_next", TaiwanNow, position: 1);

            // 用 ProcessAllQueues：會先統一處理過期，再逐台設備補位。
            queues.ProcessAllQueues();

            Assert.Equal((int)ReservationStatus.Completed, ReservationStatusOf(expired));
            Assert.NotNull(Value("SELECT EndTime FROM Reservations WHERE Id = @Id", expired));
            Assert.Equal(1, TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = 'q_next' AND Status = 1", equipmentId));
            Assert.Empty(QueueRows(equipmentId));
        }
    }
}
