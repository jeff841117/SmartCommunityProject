using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 預約與排隊規則的回歸測試（2026-12 Codex 檢閱指出的第一批問題）。
    // 每個測試對應一個曾經存在的錯誤，修正前會失敗：
    // 1. 排隊補位沒有扣掉未來預約保留的名額，會把預約者的時段讓給排隊的人。
    // 2. 預約到點時只要有人排隊就改成排隊，預約者反而要排在後面。
    // 3. 兩台設備同時到期時，處理第一台的補位流程會順便把第二台改成已完成，第二台就沒有補位。
    // 4. 已完成、已取消的預約還能再「取消」；排隊中的預約取消後，排隊紀錄沒有一起移除。
    // 5. 預估等待時間把「分鐘」再除以 60（整數除法），30 分鐘的設備顯示等 0 分鐘。
    // 之後若規則再調整：在這裡補一個會觸發新規則的情境。
    [Collection("Database")]
    public class ReservationQueueRuleTests
    {
        private static DateTime TaiwanNow => DateTime.UtcNow.AddHours(8);

        private static int InsertReservation(byte equipmentId, string userId, ReservationStatus status, DateTime startTime,
            DateTime? reservedStart = null, int durationMinutes = 60)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status, ReservedStartTime, ReservedEndTime, DurationMinutes)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, @StartTime, @StartTime, @Status, @ReservedStart, DATEADD(MINUTE, @Duration, @ReservedStart), @Duration)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.Add("@StartTime", System.Data.SqlDbType.DateTime2).Value = startTime;
            command.Parameters.AddWithValue("@Status", (int)status);
            command.Parameters.Add("@ReservedStart", System.Data.SqlDbType.DateTime2).Value = (object?)reservedStart ?? DBNull.Value;
            command.Parameters.AddWithValue("@Duration", durationMinutes);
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

        // 第二台測試設備（名稱同樣以「並行測試設備」開頭，ResetAndCreateEquipment 下次會一起清掉）。
        private static byte CreateSecondEquipment(byte maxUsers, short availableMinutes)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Equipment (equipmentName, maxUsers, availableTime, openTime, closeTime, IsEnabled, EquipmentCategory)
                OUTPUT INSERTED.id
                VALUES (N'並行測試設備2', @maxUsers, @availableTime, '00:00:00', '23:59:59', 1, N'場館');", connection);
            command.Parameters.AddWithValue("@maxUsers", maxUsers);
            command.Parameters.AddWithValue("@availableTime", availableMinutes);
            return Convert.ToByte(command.ExecuteScalar());
        }

        private static int StatusOf(int reservationId) =>
            (int)Scalar("SELECT Status FROM Reservations WHERE Id = @Id", reservationId)!;

        private static object? Scalar(string sql, int id)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Id", id);
            var value = command.ExecuteScalar();
            return value == DBNull.Value ? null : value;
        }

        private static int InProgressCountOf(byte equipmentId, string userId) =>
            TestDatabase.Scalar($"SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = '{userId}' AND Status = 1", equipmentId);

        private static int QueueCount(byte equipmentId) =>
            TestDatabase.Scalar("SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId", equipmentId);

        [Fact]
        public void 補位_不會佔用未來預約保留的名額()
        {
            // 單人設備、每次 60 分鐘；A 預約 20 分鐘後開始，B 正在排隊。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (_, queues) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            InsertReservation(equipmentId, "qr_a", ReservationStatus.Scheduled, now.AddMinutes(20), reservedStart: now.AddMinutes(20));
            InsertQueue(equipmentId, "qr_b", 1);

            // 設備現在是空的，但 B 用 60 分鐘會壓到 A 的時段：不能補位，B 繼續排隊。
            queues.ProcessEquipmentQueue(equipmentId);

            Assert.Equal(0, InProgressCountOf(equipmentId, "qr_b"));
            Assert.Equal(1, QueueCount(equipmentId));
        }

        [Fact]
        public void 補位_未來預約不重疊時照常補上()
        {
            // 對照組：A 的預約在 3 小時後，和 B 的 60 分鐘不重疊，B 可以補上。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (_, queues) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            InsertReservation(equipmentId, "qr_a", ReservationStatus.Scheduled, now.AddHours(3), reservedStart: now.AddHours(3));
            InsertQueue(equipmentId, "qr_b", 1);

            queues.ProcessEquipmentQueue(equipmentId);

            Assert.Equal(1, InProgressCountOf(equipmentId, "qr_b"));
            Assert.Equal(0, QueueCount(equipmentId));
        }

        [Fact]
        public void 預約到點_有空位時預約者直接開始_不用排在排隊者後面()
        {
            // B 在排隊（因為名額保留給 A 而補不上）；A 的預約時間到了，設備是空的。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var a = InsertReservation(equipmentId, "qr_a", ReservationStatus.Scheduled, now.AddMinutes(-1), reservedStart: now.AddMinutes(-1));
            InsertQueue(equipmentId, "qr_b", 1);

            reservations.AutoCompleteExpiredReservations();

            Assert.Equal((int)ReservationStatus.InProgress, StatusOf(a));
            Assert.Equal(0, InProgressCountOf(equipmentId, "qr_b"));
            Assert.Equal(1, QueueCount(equipmentId));
        }

        [Fact]
        public void 兩台設備同時到期_兩台的排隊者都會補上()
        {
            var first = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var second = CreateSecondEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var twoHoursAgo = TaiwanNow.AddHours(-2);
            InsertReservation(first, "qr_old1", ReservationStatus.InProgress, twoHoursAgo);
            InsertReservation(second, "qr_old2", ReservationStatus.InProgress, twoHoursAgo);
            InsertQueue(first, "qr_next1", 1);
            InsertQueue(second, "qr_next2", 1);

            reservations.AutoCompleteExpiredReservations();

            Assert.Equal(1, InProgressCountOf(first, "qr_next1"));
            Assert.Equal(1, InProgressCountOf(second, "qr_next2"));
            Assert.Equal(0, QueueCount(first));
            Assert.Equal(0, QueueCount(second));
        }

        [Fact]
        public void 取消預約_已完成與已取消的不能再取消()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var completed = InsertReservation(equipmentId, "qr_a", ReservationStatus.Completed, TaiwanNow.AddHours(-3));
            var cancelled = InsertReservation(equipmentId, "qr_a", ReservationStatus.Cancelled, TaiwanNow.AddHours(-2));

            Assert.False(reservations.CancelReservation(completed, "qr_a"));
            Assert.False(reservations.CancelReservation(cancelled, "qr_a"));

            Assert.Equal((int)ReservationStatus.Completed, StatusOf(completed));
            Assert.Null(Scalar("SELECT EndTime FROM Reservations WHERE Id = @Id", completed));
            Assert.Null(Scalar("SELECT EndTime FROM Reservations WHERE Id = @Id", cancelled));
        }

        [Fact]
        public void 取消預約_排隊中的預約會一起移除排隊紀錄並重算順位()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "qr_busy", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-5));
            var waiting = InsertReservation(equipmentId, "qr_a", ReservationStatus.Waiting, TaiwanNow.AddMinutes(-2), reservedStart: TaiwanNow.AddMinutes(-2));
            InsertQueue(equipmentId, "qr_a", 1, reservationId: waiting);
            InsertQueue(equipmentId, "qr_b", 2);

            Assert.True(reservations.CancelReservation(waiting, "qr_a"));

            Assert.Equal((int)ReservationStatus.Cancelled, StatusOf(waiting));
            Assert.Equal(0, TestDatabase.Scalar("SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = 'qr_a'", equipmentId));
            // 後面的人往前補成第 1 位。
            Assert.Equal(1, TestDatabase.Scalar("SELECT Position FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = 'qr_b'", equipmentId));
        }

        [Fact]
        public void 預估等待時間_以分鐘計算並扣掉前一位已經用掉的時間()
        {
            // 30 分鐘的單人設備，前一位 10 分鐘前開始：排第 1 位約等 20 分鐘，排第 2 位約等 50 分鐘。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 30);
            var (reservations, _) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "qr_busy", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-10));

            var first = reservations.CreateReservation(equipmentId, "qr_a");
            var second = reservations.CreateReservation(equipmentId, "qr_b");

            Assert.Equal(1, first.WaitingPosition);
            Assert.InRange(first.EstimatedWaitTime!.Value, 19, 20);
            Assert.Equal(2, second.WaitingPosition);
            Assert.InRange(second.EstimatedWaitTime!.Value, 49, 50);
        }

        [Fact]
        public void 預估等待時間_因保留名額而排隊時_等到預約者用完()
        {
            // 單人設備、60 分鐘，現在沒人用，但 20 分鐘後有一筆 60 分鐘的預約：
            // 立即預約會改成排隊，要等那筆預約用完（約 80 分鐘後），不可以顯示「等 0 分鐘」。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            InsertReservation(equipmentId, "qr_r", ReservationStatus.Scheduled, now.AddMinutes(20), reservedStart: now.AddMinutes(20));

            var result = reservations.CreateReservation(equipmentId, "qr_a");

            Assert.Equal("此設備後續時段已有未來預約保留名額，已改為加入排隊", result.Message);
            // ReservedEndTime 是 datetime 欄位（精度約 3 毫秒），存進去可能進位幾毫秒，
            // 分鐘數無條件進位後會是 80 或 81；79 是測試執行較慢時的情況。
            Assert.InRange(result.EstimatedWaitTime!.Value, 79, 81);
        }

        [Fact]
        public void 取消未來預約後_因保留名額而排隊的人馬上補上()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var reserved = InsertReservation(equipmentId, "qr_r", ReservationStatus.Scheduled, now.AddMinutes(20), reservedStart: now.AddMinutes(20));
            InsertQueue(equipmentId, "qr_b", 1);

            Assert.True(reservations.CancelReservation(reserved, "qr_r"));

            Assert.Equal(1, InProgressCountOf(equipmentId, "qr_b"));
            Assert.Equal(0, QueueCount(equipmentId));
        }

        [Fact]
        public void 同一台設備大量同時到期_一輪就補滿而且剩下的順位連續()
        {
            // 第三批（效能）改成「先一次結束所有過期預約，再每台設備補位一次」、順位用一個 UPDATE 重算：
            // 結果要和以前一筆一筆處理完全相同。30 人設備、30 筆過期、60 人排隊 → 補上前 30 位，剩下 30 位順位是 1～30。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 30, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var twoHoursAgo = TaiwanNow.AddHours(-2);
            for (var i = 1; i <= 30; i++)
            {
                InsertReservation(equipmentId, $"qr_old{i}", ReservationStatus.InProgress, twoHoursAgo);
            }
            for (var i = 1; i <= 60; i++)
            {
                InsertQueue(equipmentId, $"qr_q{i}", i);
            }

            reservations.AutoCompleteExpiredReservations();

            Assert.Equal(30, TestDatabase.Scalar("SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = 1", equipmentId));
            Assert.Equal(30, TestDatabase.Scalar("SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = 2", equipmentId));
            // 補上的是排最前面的 30 位。
            Assert.Equal(30, TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = 1 AND UserId IN (" +
                string.Join(",", Enumerable.Range(1, 30).Select(i => $"'qr_q{i}'")) + ")", equipmentId));
            // 剩下 30 位：順位 1～30 連續，而且照原本的先後（qr_q31 變第 1 位）。
            Assert.Equal(30, QueueCount(equipmentId));
            Assert.Equal(30, TestDatabase.Scalar("SELECT COUNT(DISTINCT Position) FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND Position BETWEEN 1 AND 30 AND QueuePosition = Position", equipmentId));
            Assert.Equal(1, TestDatabase.Scalar("SELECT Position FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = 'qr_q31'", equipmentId));
            Assert.Equal(30, TestDatabase.Scalar("SELECT Position FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = 'qr_q60'", equipmentId));
        }

        [Fact]
        public void 查詢我的使用中預約_不會改資料_也不顯示使用時間已到的預約()
        {
            // 查詢不再順便跑過期處理（交給背景服務）；時間已到、還沒被背景服務結束的預約，清單直接不顯示。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 2, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var expired = InsertReservation(equipmentId, "qr_me", ReservationStatus.InProgress, TaiwanNow.AddHours(-2));
            var running = InsertReservation(equipmentId, "qr_me", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-10));
            InsertQueue(equipmentId, "qr_wait", 1);

            var mine = reservations.GetActiveReservations("qr_me");

            Assert.Equal(new[] { running }, mine.Select(r => r.Id));
            // 時間已到的那筆先出現在歷史、顯示成已完成，兩邊都找得到，不會短暫消失。
            var history = reservations.GetHistoryReservations("qr_me");
            var shown = Assert.Single(history);
            Assert.Equal(expired, shown.Id);
            Assert.Equal((int)ReservationStatus.Completed, shown.Status);
            Assert.NotNull(shown.EndTime);
            // 沒有寫入：過期的那筆還是使用中、排隊的人沒有被補上（由背景服務處理）。
            Assert.Equal((int)ReservationStatus.InProgress, StatusOf(expired));
            Assert.Equal(1, QueueCount(equipmentId));
        }

        [Fact]
        public void 立即預約_有空位但已經有人排隊時_要排在後面不能插隊()
        {
            // 模擬「有人剛結束使用、補位還沒做完」的空檔：設備是空的，但 B 還在排隊。
            // 這時 C 立即預約不可以直接開始，要排在 B 後面；補位接著會先補 B。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, queues) = TestDatabase.CreateRepositories();
            InsertQueue(equipmentId, "qr_b", 1);

            var result = reservations.CreateReservation(equipmentId, "qr_c");

            Assert.True(result.Success);
            Assert.Equal("目前已有其他人在排隊，已依順序加入排隊", result.Message);
            Assert.Equal(2, result.WaitingPosition);
            Assert.Equal(0, InProgressCountOf(equipmentId, "qr_c"));

            queues.ProcessEquipmentQueue(equipmentId);
            Assert.Equal(1, InProgressCountOf(equipmentId, "qr_b"));
            Assert.Equal(0, InProgressCountOf(equipmentId, "qr_c"));
        }

        [Fact]
        public void 預估等待時間_多人設備依最早空出的名額計算()
        {
            // 2 人設備、60 分鐘：兩位分別在 50 與 10 分鐘前開始。
            // 第 1 位等最早空出的名額（約 10 分鐘），第 2 位等另一個名額（約 50 分鐘）。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 2, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "qr_u1", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-50));
            InsertReservation(equipmentId, "qr_u2", ReservationStatus.InProgress, TaiwanNow.AddMinutes(-10));

            var first = reservations.CreateReservation(equipmentId, "qr_a");
            var second = reservations.CreateReservation(equipmentId, "qr_b");

            Assert.InRange(first.EstimatedWaitTime!.Value, 9, 10);
            Assert.InRange(second.EstimatedWaitTime!.Value, 49, 50);
        }
    }
}
