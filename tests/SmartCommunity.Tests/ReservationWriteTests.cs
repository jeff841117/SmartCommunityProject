using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 預約 Repository「寫入流程」的測試：立即預約、未來預約、取消、結束使用、管理者強制結束／取消、改期與預覽。
    // 用途：改用 Dapper 時，確認每一種分支的回傳訊息與寫進資料庫的欄位都和原本一樣。
    // 並行與鎖的行為另有 ReservationConcurrencyTests / EquipmentLockTests。
    // 之後若新增檢查規則：在對應測試補一個會觸發該規則的情境，並比對訊息與資料。
    [Collection("Database")]
    public class ReservationWriteTests
    {
        private static DateTime TaiwanNow => DateTime.UtcNow.AddHours(8);

        private static int InsertReservation(byte equipmentId, string userId, ReservationStatus status, DateTime startTime,
            DateTime? reservedStart = null, DateTime? reservedEnd = null)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status, ReservedStartTime, ReservedEndTime, DurationMinutes)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, @StartTime, @StartTime, @Status, @ReservedStart, @ReservedEnd, 60)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.Add("@StartTime", System.Data.SqlDbType.DateTime2).Value = startTime;
            command.Parameters.AddWithValue("@Status", (int)status);
            command.Parameters.Add("@ReservedStart", System.Data.SqlDbType.DateTime).Value = (object?)reservedStart ?? DBNull.Value;
            command.Parameters.Add("@ReservedEnd", System.Data.SqlDbType.DateTime).Value = (object?)reservedEnd ?? DBNull.Value;
            return (int)command.ExecuteScalar()!;
        }

        private static void InsertQueue(byte equipmentId, string userId, int position)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO WaitingQueue (EquipmentId, UserId, QueueTime, Position, QueuePosition)
                VALUES (@EquipmentId, @UserId, SYSDATETIME(), @Position, @Position)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@Position", position);
            command.ExecuteNonQuery();
        }

        // 讀一筆預約的某個欄位（NULL 回 null）。
        private static object? Field(int reservationId, string column)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand($"SELECT {column} FROM Reservations WHERE Id = @Id", connection);
            command.Parameters.AddWithValue("@Id", reservationId);
            var value = command.ExecuteScalar();
            return value == DBNull.Value ? null : value;
        }

        private static int Count(string where, byte equipmentId) =>
            TestDatabase.Scalar($"SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND {where}", equipmentId);

        private static int LatestReservationId(byte equipmentId, string userId) =>
            TestDatabase.Scalar($"SELECT MAX(Id) FROM Reservations WHERE EquipmentId = @EquipmentId AND UserId = '{userId}'", equipmentId);

        [Fact]
        public void 立即預約_各種檢查與有空位或滿額的結果正確()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 120);
            var (reservations, _) = TestDatabase.CreateRepositories();

            Assert.Equal("設備不存在", reservations.CreateReservation(250, "rw_a").Message);

            // 有空位：直接開始使用。
            var first = reservations.CreateReservation(equipmentId, "rw_a");
            Assert.True(first.Success);
            Assert.Equal("預約成功，立即開始使用", first.Message);
            var aId = LatestReservationId(equipmentId, "rw_a");
            Assert.Equal((int)ReservationStatus.InProgress, Field(aId, "Status"));

            // 同一人重複預約。
            var duplicate = reservations.CreateReservation(equipmentId, "rw_a");
            Assert.False(duplicate.Success);
            Assert.Equal("您在此設備已有進行中的預約，無法重複預約", duplicate.Message);

            // 滿額：加入排隊，回傳順位與預估等待（單位是分鐘）。
            // rw_a 剛開始用 120 分鐘的設備，排第 1 位約等 120 分鐘。
            // （以前算成「順位 × 使用小時數」= 2，單位錯了；規則見 ReservationQueueRuleTests 的預估等待時間測試。）
            var queued = reservations.CreateReservation(equipmentId, "rw_b");
            Assert.True(queued.Success);
            Assert.Equal("設備已滿，已加入排隊", queued.Message);
            Assert.Equal(1, queued.WaitingPosition);
            Assert.Equal(120, queued.EstimatedWaitTime);
            Assert.NotNull(queued.ExpectedStartTime);

            using (var connection = new SqlConnection(TestDatabase.ConnectionString))
            {
                connection.Open();
                using var command = new SqlCommand(@"
                    SELECT Position, QueuePosition, QueueType, QueueStatus,
                           CASE WHEN QueuedAt IS NULL THEN 0 ELSE 1 END,
                           CASE WHEN ReservationId IS NULL THEN 1 ELSE 0 END,
                           CASE WHEN ExpectedAvailableTime IS NULL THEN 1 ELSE 0 END
                    FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = 'rw_b'", connection);
                command.Parameters.AddWithValue("@EquipmentId", equipmentId);
                using var reader = command.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal(1, reader.GetInt32(1));
                Assert.Equal(1, reader.GetInt32(2));
                Assert.Equal(1, reader.GetInt32(3));
                Assert.Equal(1, reader.GetInt32(4));
                Assert.Equal(1, reader.GetInt32(5));
                Assert.Equal(1, reader.GetInt32(6));
            }

            // 已在排隊中。
            var again = reservations.CreateReservation(equipmentId, "rw_b");
            Assert.False(again.Success);
            Assert.Equal("您已在此設備的排隊隊伍中，請耐心等候", again.Message);

            // 第二位排隊者順位是 2。
            Assert.Equal(2, reservations.CreateReservation(equipmentId, "rw_c").WaitingPosition);

            // 不在開放時間內：把開放時間改成「現在之後的一小段」。
            var now = TaiwanNow.TimeOfDay;
            if (now < new TimeSpan(23, 0, 0))
            {
                TestDatabase.Execute(
                    $"UPDATE Equipment SET openTime = '{now.Add(TimeSpan.FromMinutes(30)):hh\\:mm\\:ss}', closeTime = '23:59:59' WHERE Id = @EquipmentId",
                    equipmentId);
                var closed = reservations.CreateReservation(equipmentId, "rw_d");
                Assert.False(closed.Success);
                Assert.Equal("不在設備開放時間內", closed.Message);
            }
        }

        [Fact]
        public void 立即預約_後續時段被未來預約保留時改為排隊()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            InsertReservation(equipmentId, "rw_future", ReservationStatus.Scheduled, now.AddMinutes(30),
                reservedStart: now.AddMinutes(30), reservedEnd: now.AddMinutes(90));

            var result = reservations.CreateReservation(equipmentId, "rw_a");

            Assert.True(result.Success);
            Assert.Equal("此設備後續時段已有未來預約保留名額，已改為加入排隊", result.Message);
            Assert.Equal(1, result.WaitingPosition);
            Assert.Equal(0, Count("Status = 1", equipmentId));
        }

        [Fact]
        public void 未來預約_各種檢查與成功寫入的欄位正確()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var day = TaiwanNow.Date.AddDays(3);
            var date = day.ToString("yyyy-MM-dd");

            FutureReservationRequestViewModel Request(string time, string user = "rw_a", string? d = null, bool confirm = false) =>
                new() { EquipmentId = equipmentId, ReservationDate = d ?? date, SelectedSlotStartTime = time, ConfirmQueueExpected = confirm };

            Assert.Equal("設備不存在", reservations.CreateScheduledReservation(new FutureReservationRequestViewModel { EquipmentId = 250, ReservationDate = date, SelectedSlotStartTime = "10:00" }, "rw_a").Message);
            Assert.Equal("預約日期格式不正確", reservations.CreateScheduledReservation(Request("10:00", d: "not-a-date"), "rw_a").Message);
            Assert.Equal("預約時段格式不正確", reservations.CreateScheduledReservation(Request("xx"), "rw_a").Message);
            Assert.Equal("該時段已過期，請刷新頁面", reservations.CreateScheduledReservation(Request("10:00", d: TaiwanNow.Date.AddDays(-1).ToString("yyyy-MM-dd")), "rw_a").Message);
            // 最晚開始時間 = 關門 23:59:59 - 60 分鐘 = 22:59:59。
            Assert.Equal("選擇的時段不在設備可預約範圍內", reservations.CreateScheduledReservation(Request("23:30"), "rw_a").Message);

            var success = reservations.CreateScheduledReservation(Request("10:00"), "rw_a");
            Assert.True(success.Success);
            Assert.Equal("未來時段預約成功", success.Message);
            Assert.False(success.QueueExpected);
            Assert.Equal(day.AddHours(10), success.ScheduledStartTime);
            Assert.Equal(day.AddHours(11), success.ScheduledEndTime);

            var id = LatestReservationId(equipmentId, "rw_a");
            Assert.Equal((int)ReservationStatus.Scheduled, Field(id, "Status"));
            Assert.Equal(day.AddHours(10), Field(id, "StartTime"));
            Assert.Null(Field(id, "EndTime"));
            Assert.Equal(day.AddHours(10), Field(id, "ReservedStartTime"));
            Assert.Equal(day.AddHours(11), Field(id, "ReservedEndTime"));
            Assert.Equal(60, Field(id, "DurationMinutes"));
            Assert.Equal(2, Field(id, "ReservationType"));
            Assert.NotNull(Field(id, "CreatedAt"));
            Assert.NotNull(Field(id, "ReservationTime"));

            // 自己同時段已有預約。
            Assert.Equal("您在這個時段已有其他預約，請改選其他時間",
                reservations.CreateScheduledReservation(Request("10:30"), "rw_a").Message);

            // 名額 1 已被保留：別人訂同時段 → 保留名額已滿。
            Assert.Equal("此時段的保留名額已滿，請改選其他時間",
                reservations.CreateScheduledReservation(Request("10:30", user: "rw_b"), "rw_b").Message);

            // 已有使用中的預約，不能再建立未來預約。
            InsertReservation(equipmentId, "rw_c", ReservationStatus.InProgress, TaiwanNow);
            Assert.Equal("您目前已有進行中的預約，請先結束使用後再建立未來預約",
                reservations.CreateScheduledReservation(Request("15:00", user: "rw_c"), "rw_c").Message);
        }

        [Fact]
        public void 未來預約_預估需要排隊時先要求確認_確認後以排隊預期狀態建立()
        {
            // 每次使用 600 分鐘、名額 1、目前 1 人使用中、5 人排隊：
            // 到明天 00:00 最多再輪 2 次，前面仍有人等 → 預估需要排隊。
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 600);
            var (reservations, _) = TestDatabase.CreateRepositories();
            InsertReservation(equipmentId, "rw_busy", ReservationStatus.InProgress, TaiwanNow);
            for (var i = 1; i <= 5; i++)
            {
                InsertQueue(equipmentId, $"rw_q{i}", i);
            }

            var tomorrow = TaiwanNow.Date.AddDays(1);
            var request = new FutureReservationRequestViewModel
            {
                EquipmentId = equipmentId,
                ReservationDate = tomorrow.ToString("yyyy-MM-dd"),
                SelectedSlotStartTime = "00:00"
            };

            var needConfirm = reservations.CreateScheduledReservation(request, "rw_a");
            Assert.False(needConfirm.Success);
            Assert.True(needConfirm.RequiresConfirmation);
            Assert.True(needConfirm.QueueExpected);
            Assert.StartsWith("依目前隊列推算，到這個時段時前面可能仍有", needConfirm.Message);
            Assert.Equal(tomorrow, needConfirm.ScheduledStartTime);
            Assert.Equal(0, Count("UserId = 'rw_a'", equipmentId));

            request.ConfirmQueueExpected = true;
            var confirmed = reservations.CreateScheduledReservation(request, "rw_a");
            Assert.True(confirmed.Success);
            Assert.True(confirmed.QueueExpected);
            Assert.Equal("未來時段預約已建立，但依目前推算到時仍可能需要排隊，系統會到點時自動併入排隊尾端", confirmed.Message);

            var id = LatestReservationId(equipmentId, "rw_a");
            Assert.Equal((int)ReservationStatus.ScheduledQueueExpected, Field(id, "Status"));
            Assert.Equal(3, Field(id, "ReservationType"));
            Assert.Equal(600, Field(id, "DurationMinutes"));
        }

        [Fact]
        public void 取消與結束使用_只能操作自己的_並觸發補位()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var scheduled = InsertReservation(equipmentId, "rw_a", ReservationStatus.Scheduled, now.AddDays(1),
                reservedStart: now.Date.AddDays(3).AddHours(9), reservedEnd: now.Date.AddDays(3).AddHours(10));
            var active = InsertReservation(equipmentId, "rw_a", ReservationStatus.InProgress, now);
            InsertQueue(equipmentId, "rw_next", 1);

            // 不是自己的、不存在的：失敗。
            Assert.False(reservations.CancelReservation(scheduled, "rw_other"));
            Assert.False(reservations.CancelReservation(-1, "rw_a"));
            Assert.False(reservations.EndUsage(active, "rw_other"));
            Assert.False(reservations.EndUsage(scheduled, "rw_a")); // 不是使用中

            // 取消未來預約：狀態改已取消、寫入結束時間，不觸發補位。
            Assert.True(reservations.CancelReservation(scheduled, "rw_a"));
            Assert.Equal((int)ReservationStatus.Cancelled, Field(scheduled, "Status"));
            Assert.NotNull(Field(scheduled, "EndTime"));
            Assert.Equal(0, Count("UserId = 'rw_next'", equipmentId));

            // 結束使用：改已完成，排隊的人補上。
            Assert.True(reservations.EndUsage(active, "rw_a"));
            Assert.Equal((int)ReservationStatus.Completed, Field(active, "Status"));
            Assert.NotNull(Field(active, "EndTime"));
            Assert.Equal(1, Count("UserId = 'rw_next' AND Status = 1", equipmentId));

            // 取消使用中的預約：也會觸發補位。
            var nextId = LatestReservationId(equipmentId, "rw_next");
            InsertQueue(equipmentId, "rw_third", 1);
            Assert.True(reservations.CancelReservation(nextId, "rw_next"));
            Assert.Equal((int)ReservationStatus.Cancelled, Field(nextId, "Status"));
            Assert.Equal(1, Count("UserId = 'rw_third' AND Status = 1", equipmentId));
        }

        [Fact]
        public void 管理者強制結束與取消未來預約_記錄操作者並只處理對應狀態()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var active = InsertReservation(equipmentId, "rw_a", ReservationStatus.InProgress, now);
            var scheduled = InsertReservation(equipmentId, "rw_b", ReservationStatus.ScheduledQueueExpected, now,
                reservedStart: now.Date.AddDays(3).AddHours(9), reservedEnd: now.Date.AddDays(3).AddHours(10));
            var scheduled2 = InsertReservation(equipmentId, "rw_c", ReservationStatus.Scheduled, now,
                reservedStart: now.Date.AddDays(3).AddHours(12), reservedEnd: now.Date.AddDays(3).AddHours(13));
            InsertQueue(equipmentId, "rw_next", 1);

            Assert.False(reservations.ForceEndUsage(scheduled, 9));             // 不是使用中
            Assert.False(reservations.ForceCancelScheduledReservation(active, 9)); // 不是未來預約

            Assert.True(reservations.ForceEndUsage(active, 9));
            Assert.Equal((int)ReservationStatus.Completed, Field(active, "Status"));
            Assert.NotNull(Field(active, "EndTime"));
            Assert.NotNull(Field(active, "ActualEndTime"));
            Assert.Equal(2, Field(active, "EndedByType"));
            Assert.Equal(9, Field(active, "EndedByUserId"));
            Assert.Equal(1, Count("UserId = 'rw_next' AND Status = 1", equipmentId));

            Assert.True(reservations.ForceCancelScheduledReservation(scheduled, 9));
            Assert.Equal((int)ReservationStatus.Cancelled, Field(scheduled, "Status"));
            Assert.Equal("管理者於後台取消未來預約", Field(scheduled, "CancelReason"));
            Assert.Equal(9, Field(scheduled, "CancelledByUserId"));
            Assert.NotNull(Field(scheduled, "CancelledAt"));

            // 沒有操作者編號時存 NULL。
            Assert.True(reservations.ForceCancelScheduledReservation(scheduled2, null));
            Assert.Null(Field(scheduled2, "CancelledByUserId"));

            var nextId = LatestReservationId(equipmentId, "rw_next");
            Assert.True(reservations.ForceEndUsage(nextId, null));
            Assert.Null(Field(nextId, "EndedByUserId"));
        }

        [Fact]
        public void 管理者改期與預覽_檢查規則與更新欄位正確()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 2, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var day = TaiwanNow.Date.AddDays(3);
            var target = InsertReservation(equipmentId, "rw_a", ReservationStatus.ScheduledQueueExpected, day.AddHours(9),
                reservedStart: day.AddHours(9), reservedEnd: day.AddHours(10));
            InsertReservation(equipmentId, "rw_a", ReservationStatus.Scheduled, day.AddHours(14),
                reservedStart: day.AddHours(14), reservedEnd: day.AddHours(15));
            var active = InsertReservation(equipmentId, "rw_b", ReservationStatus.InProgress, TaiwanNow);
            TestDatabase.Execute($"UPDATE Reservations SET CancelReason = N'舊原因', ActualStartTime = GETDATE() WHERE Id = {target} AND @EquipmentId > 0", equipmentId);

            AdminRescheduleReservationFormViewModel Form(int id, string time, string? date = null) =>
                new() { ReservationId = id, ReservationDate = date ?? day.ToString("yyyy-MM-dd"), SelectedSlotStartTime = time };

            Assert.Equal("找不到要調整的預約", reservations.RescheduleScheduledReservation(Form(-1, "11:00"), 9).Message);
            Assert.Equal("找不到可調整的未來預約，或該預約已經開始", reservations.RescheduleScheduledReservation(Form(active, "11:00"), 9).Message);
            Assert.Equal("新的預約日期格式不正確", reservations.PreviewRescheduleScheduledReservation(Form(target, "11:00", "bad")).Message);
            Assert.Equal("新的預約時段格式不正確", reservations.PreviewRescheduleScheduledReservation(Form(target, "bad")).Message);
            Assert.Equal("新的預約時間必須晚於目前時間", reservations.PreviewRescheduleScheduledReservation(Form(target, "11:00", TaiwanNow.Date.AddDays(-1).ToString("yyyy-MM-dd"))).Message);
            Assert.Equal("新的時段不在設備可預約範圍內", reservations.PreviewRescheduleScheduledReservation(Form(target, "23:30")).Message);
            Assert.Equal("該會員在新的時段已有其他預約，請改選其他時間", reservations.PreviewRescheduleScheduledReservation(Form(target, "14:30")).Message);

            var preview = reservations.PreviewRescheduleScheduledReservation(Form(target, "11:00"));
            Assert.True(preview.CanReschedule);
            Assert.False(preview.QueueExpected);
            Assert.Equal(0, preview.ReservedCapacityCount);
            Assert.Equal(ReservationDisplayHelper.GetStatusText((int)ReservationStatus.Scheduled), preview.TargetStatusText);
            Assert.Equal(day.AddHours(11).ToString("yyyy-MM-dd HH:mm"), preview.ScheduledStartTimeText);
            Assert.Equal(day.AddHours(12).ToString("yyyy-MM-dd HH:mm"), preview.ScheduledEndTimeText);

            var result = reservations.RescheduleScheduledReservation(Form(target, "11:00"), 9);
            Assert.True(result.Success);
            Assert.Equal("管理者已成功調整預約時段", result.Message);
            Assert.Equal(day.AddHours(11), result.ScheduledStartTime);

            // 時段更新、狀態依推算改回 Scheduled，實際開始時間與取消資訊清空。
            Assert.Equal(day.AddHours(11), Field(target, "StartTime"));
            Assert.Equal(day.AddHours(11), Field(target, "ReservedStartTime"));
            Assert.Equal(day.AddHours(12), Field(target, "ReservedEndTime"));
            Assert.Equal(60, Field(target, "DurationMinutes"));
            Assert.Equal((int)ReservationStatus.Scheduled, Field(target, "Status"));
            Assert.Equal(2, Field(target, "ReservationType"));
            Assert.Null(Field(target, "ActualStartTime"));
            Assert.Null(Field(target, "CancelReason"));
        }
    }
}
