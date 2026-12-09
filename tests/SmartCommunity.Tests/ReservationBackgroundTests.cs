using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 預約 Repository「背景流程」的測試：使用時間已過自動結束、未來預約到點後轉成使用中或併入排隊。
    // 用途：改用 Dapper 時，確認背景服務每一輪做的事和原本一樣。
    // 之後若到點流轉加了新規則：在這裡補一個會觸發該規則的情境，並比對狀態與排隊資料。
    [Collection("Database")]
    public class ReservationBackgroundTests
    {
        private static DateTime TaiwanNow => DateTime.UtcNow.AddHours(8);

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

        private static void InsertQueue(byte equipmentId, string userId, int position, int? reservationId = null)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO WaitingQueue (EquipmentId, UserId, QueueTime, Position, QueuePosition, ReservationId)
                VALUES (@EquipmentId, @UserId, SYSDATETIME(), @Position, @Position, @ReservationId)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@Position", position);
            command.Parameters.AddWithValue("@ReservationId", (object?)reservationId ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        private static object? Field(int reservationId, string column)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand($"SELECT {column} FROM Reservations WHERE Id = @Id", connection);
            command.Parameters.AddWithValue("@Id", reservationId);
            var value = command.ExecuteScalar();
            return value == DBNull.Value ? null : value;
        }

        [Fact]
        public void 使用時間已過_自動結束並補位_未過期的不動()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 2, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var expired = InsertReservation(equipmentId, "bg_old", ReservationStatus.InProgress, TaiwanNow.AddHours(-2));
            var running = InsertReservation(equipmentId, "bg_now", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-10));
            InsertQueue(equipmentId, "bg_next", 1);

            reservations.AutoCompleteExpiredReservations();

            Assert.Equal((int)ReservationStatus.Completed, Field(expired, "Status"));
            Assert.NotNull(Field(expired, "EndTime"));
            Assert.Equal((int)ReservationStatus.InProgress, Field(running, "Status"));
            Assert.Null(Field(running, "EndTime"));
            Assert.Equal(1, TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = 'bg_next' AND Status = 1", equipmentId));
            Assert.Equal(0, TestDatabase.Scalar("SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId", equipmentId));
        }

        [Fact]
        public void 未來預約到點_有空位且沒人排隊時直接轉成使用中_未到點的不動()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var due = InsertReservation(equipmentId, "bg_due", ReservationStatus.ScheduledQueueExpected, TaiwanNow.AddMinutes(-1),
                reservedStart: TaiwanNow.AddMinutes(-1));
            var later = InsertReservation(equipmentId, "bg_later", ReservationStatus.Scheduled, TaiwanNow.AddHours(3),
                reservedStart: TaiwanNow.AddHours(3));
            var before = TaiwanNow.AddSeconds(-5);

            reservations.AutoCompleteExpiredReservations();

            Assert.Equal((int)ReservationStatus.InProgress, Field(due, "Status"));
            Assert.True((DateTime)Field(due, "StartTime")! >= before);
            // 開始時間與實際開始時間寫入同一個值；兩個欄位精度不同（datetime 與 datetime2），存進去會差不到 1 毫秒。
            var startGap = (DateTime)Field(due, "StartTime")! - (DateTime)Field(due, "ActualStartTime")!;
            Assert.True(Math.Abs(startGap.TotalMilliseconds) <= 5, $"差距 {startGap.TotalMilliseconds} 毫秒");
            Assert.Equal((int)ReservationStatus.Scheduled, Field(later, "Status"));
            Assert.Null(Field(later, "ActualStartTime"));
        }

        [Fact]
        public void 未來預約到點_設備已滿時改為排隊並寫入排隊資料_已在排隊的不重複加入()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "bg_busy", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-5));
            InsertQueue(equipmentId, "bg_first", 1);
            var due = InsertReservation(equipmentId, "bg_due", ReservationStatus.Scheduled, TaiwanNow.AddMinutes(-2),
                reservedStart: TaiwanNow.AddMinutes(-2));
            // 這筆已經有對應的排隊資料：背景流程要跳過，狀態維持原樣。
            var alreadyQueued = InsertReservation(equipmentId, "bg_dup", ReservationStatus.Scheduled, TaiwanNow.AddMinutes(-1),
                reservedStart: TaiwanNow.AddMinutes(-1));
            InsertQueue(equipmentId, "bg_dup", 2, alreadyQueued);

            reservations.AutoCompleteExpiredReservations();

            Assert.Equal((int)ReservationStatus.Waiting, Field(due, "Status"));
            Assert.Equal((int)ReservationStatus.Scheduled, Field(alreadyQueued, "Status"));

            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                SELECT Position, QueuePosition, QueueType, QueueStatus, ReservationId,
                       CASE WHEN QueuedAt IS NULL THEN 0 ELSE 1 END
                FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = 'bg_due'", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(3, reader.GetInt32(0));   // 前面已有 2 筆排隊
            Assert.Equal(3, reader.GetInt32(1));
            Assert.Equal(2, reader.GetInt32(2));   // 2 = 未來預約到點轉排隊
            Assert.Equal(1, reader.GetInt32(3));
            Assert.Equal(due, reader.GetInt32(4));
            Assert.Equal(1, reader.GetInt32(5));
            Assert.False(reader.Read());
        }
    }
}
