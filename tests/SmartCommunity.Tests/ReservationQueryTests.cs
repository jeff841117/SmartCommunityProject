using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 預約 Repository「查詢類」方法的測試（我的預約、後台清單、設備預約鏈、名額統計、清理歷史）。
    // 用途：改用 Dapper 時，確認篩選條件、排序、每個欄位、NULL 預設值與顯示文字都和原本一樣。
    // 資料直接用 SQL 寫入，才能一次做出各種狀態；每個測試開始時 ResetAndCreateEquipment 會清空預約與排隊。
    // 之後若清單多了欄位：在 Seed 補上該欄位的值，並在對應測試加一行比對。
    [Collection("Database")]
    public class ReservationQueryTests
    {
        private const string User = "rq_user";
        private const string Other = "rq_other";

        private static DateTime TaiwanNow => DateTime.UtcNow.AddHours(8);

        // 一律用 datetime2 參數寫入，避免 datetime 參數的毫秒捨入讓比對失準。
        private static int InsertReservation(byte equipmentId, string userId, ReservationStatus status,
            DateTime startTime, DateTime reservationTime, DateTime? endTime = null,
            DateTime? reservedStart = null, DateTime? reservedEnd = null, int? durationMinutes = null)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Reservations (EquipmentId, UserId, StartTime, EndTime, ReservationTime, Status,
                                          ReservedStartTime, ReservedEndTime, DurationMinutes)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, @StartTime, @EndTime, @ReservationTime, @Status,
                        @ReservedStart, @ReservedEnd, @Duration)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.Add("@StartTime", System.Data.SqlDbType.DateTime2).Value = startTime;
            command.Parameters.Add("@EndTime", System.Data.SqlDbType.DateTime2).Value = (object?)endTime ?? DBNull.Value;
            command.Parameters.Add("@ReservationTime", System.Data.SqlDbType.DateTime2).Value = reservationTime;
            command.Parameters.AddWithValue("@Status", (int)status);
            // ReservedStartTime / ReservedEndTime 欄位是 datetime，先截到秒，讓比對不受捨入影響。
            command.Parameters.Add("@ReservedStart", System.Data.SqlDbType.DateTime).Value = (object?)reservedStart ?? DBNull.Value;
            command.Parameters.Add("@ReservedEnd", System.Data.SqlDbType.DateTime).Value = (object?)reservedEnd ?? DBNull.Value;
            command.Parameters.AddWithValue("@Duration", (object?)durationMinutes ?? DBNull.Value);
            return (int)command.ExecuteScalar()!;
        }

        private static int InsertQueue(byte equipmentId, string userId, DateTime queueTime, int position,
            int? queuePosition = null, int? queueType = null)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO WaitingQueue (EquipmentId, UserId, QueueTime, Position, QueuePosition, QueueType)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, @QueueTime, @Position, @QueuePosition, @QueueType)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.Add("@QueueTime", System.Data.SqlDbType.DateTime2).Value = queueTime;
            command.Parameters.AddWithValue("@Position", position);
            command.Parameters.AddWithValue("@QueuePosition", (object?)queuePosition ?? DBNull.Value);
            command.Parameters.AddWithValue("@QueueType", (object?)queueType ?? DBNull.Value);
            return (int)command.ExecuteScalar()!;
        }

        private static DateTime Second(DateTime value) =>
            new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second);

        [Fact]
        public void 我的使用中與後台使用中清單_篩選排序與欄位正確()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 5, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var older = InsertReservation(equipmentId, User, ReservationStatus.InProgress, now.AddMinutes(-10), now.AddMinutes(-11));
            var newer = InsertReservation(equipmentId, User, ReservationStatus.InProgress, now.AddMinutes(-5), now.AddMinutes(-6));
            var others = InsertReservation(equipmentId, Other, ReservationStatus.InProgress, now.AddMinutes(-1), now.AddMinutes(-2));
            InsertReservation(equipmentId, User, ReservationStatus.Completed, now.AddMinutes(-30), now.AddMinutes(-31), endTime: now);

            var mine = reservations.GetActiveReservations(User);

            Assert.Equal(new[] { newer, older }, mine.Select(r => r.Id));
            var first = mine[0];
            Assert.Equal(equipmentId, first.EquipmentId);
            Assert.Equal("並行測試設備", first.EquipmentName);
            Assert.Equal(User, first.UserId);
            Assert.Equal(now.AddMinutes(-5), first.StartTime);
            Assert.Equal(now.AddMinutes(-6), first.ReservationTime);
            Assert.Equal(60, first.AvailableTime);
            Assert.Equal((int)ReservationStatus.InProgress, first.Status);
            // 會員自己的清單原本就沒有填狀態文字（畫面自己顯示「使用中」），維持原樣。
            Assert.Equal(string.Empty, first.StatusText);

            // 後台清單：所有人的使用中，依開始時間新到舊，並填上狀態文字與樣式。
            var all = reservations.GetAllActiveReservations().Where(r => r.EquipmentId == equipmentId).ToList();
            Assert.Equal(new[] { others, newer, older }, all.Select(r => r.Id));
            Assert.Equal(ReservationDisplayHelper.GetStatusText((int)ReservationStatus.InProgress), all[0].StatusText);
            Assert.Equal(ReservationDisplayHelper.GetStatusCssClass((int)ReservationStatus.InProgress), all[0].StatusCssClass);
            Assert.Equal(60, all[0].AvailableTime);
        }

        [Fact]
        public void 未來預約清單_篩選排序欄位與風險摘要正確()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 2, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var slot = Second(now.Date.AddDays(3).AddHours(10));

            var later = InsertReservation(equipmentId, User, ReservationStatus.Scheduled, slot.AddHours(2), now,
                reservedStart: slot.AddHours(2), reservedEnd: slot.AddHours(3), durationMinutes: 60);
            var earlier = InsertReservation(equipmentId, User, ReservationStatus.ScheduledQueueExpected, slot, now.AddMinutes(-1),
                reservedStart: slot, reservedEnd: slot.AddHours(1), durationMinutes: null);
            var othersOverlap = InsertReservation(equipmentId, Other, ReservationStatus.Scheduled, slot, now,
                reservedStart: slot.AddMinutes(30), reservedEnd: slot.AddMinutes(90), durationMinutes: 60);
            InsertReservation(equipmentId, User, ReservationStatus.Cancelled, slot, now,
                reservedStart: slot, reservedEnd: slot.AddHours(1), durationMinutes: 60);

            var mine = reservations.GetScheduledReservations(User);

            // 只有自己的 Scheduled / ScheduledQueueExpected，依預約開始時間由早到晚。
            Assert.Equal(new[] { earlier, later }, mine.Select(r => r.Id));

            var queueExpected = mine[0];
            Assert.Equal(equipmentId, queueExpected.EquipmentId);
            Assert.Equal("並行測試設備", queueExpected.EquipmentName);
            Assert.Equal(User, queueExpected.UserId);
            Assert.Equal(slot, queueExpected.ReservedStartTime);
            Assert.Equal(slot.AddHours(1), queueExpected.ReservedEndTime);
            Assert.Equal(0, queueExpected.DurationMinutes); // NULL 視為 0
            Assert.Equal((int)ReservationStatus.ScheduledQueueExpected, queueExpected.Status);
            Assert.Equal(ReservationDisplayHelper.GetStatusText((int)ReservationStatus.ScheduledQueueExpected), queueExpected.StatusText);
            Assert.Equal(ReservationDisplayHelper.GetStatusCssClass((int)ReservationStatus.ScheduledQueueExpected), queueExpected.StatusCssClass);
            Assert.True(queueExpected.QueueExpected);
            // 和別人那筆時段重疊（排除自己），所以已保留 1 個名額。
            Assert.Equal(1, queueExpected.ReservedCapacityCount);
            Assert.Equal(0, queueExpected.ForecastWaitingCount);
            Assert.Equal("目前已保留 1 個名額，推算前方仍可能有 0 人等待，屆時可能轉入排隊尾端。", queueExpected.RiskSummary);

            var normal = mine[1];
            Assert.Equal(60, normal.DurationMinutes);
            Assert.False(normal.QueueExpected);
            Assert.Equal(0, normal.ReservedCapacityCount);
            Assert.Equal("目前已保留 0 個名額，依現況推算可正常開始使用。", normal.RiskSummary);

            // 後台清單：所有人的，依預約開始時間、再依編號。
            var all = reservations.GetAllScheduledReservations().Where(r => r.EquipmentId == equipmentId).ToList();
            Assert.Equal(new[] { earlier, othersOverlap, later }, all.Select(r => r.Id));
        }

        [Fact]
        public void 排隊清單_我的與後台的篩選排序與預設值正確()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 45);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var second = InsertQueue(equipmentId, User, now, position: 2);
            var first = InsertQueue(equipmentId, User, now.AddSeconds(1), position: 9, queuePosition: 1, queueType: 2);
            var others = InsertQueue(equipmentId, Other, now.AddSeconds(2), position: 3);

            var mine = reservations.GetWaitingQueues(User);

            Assert.Equal(new[] { first, second }, mine.Select(q => q.Id));
            var plain = mine[1];
            Assert.Equal(equipmentId, plain.EquipmentId);
            Assert.Equal("並行測試設備", plain.EquipmentName);
            Assert.Equal(User, plain.UserId);
            Assert.Equal(now, plain.QueueTime);
            Assert.Equal(2, plain.Position);
            Assert.Equal(45, plain.AverageUsageTime);
            Assert.Equal(1, plain.QueueType); // NULL 視為 1
            Assert.Equal(ReservationDisplayHelper.GetQueueTypeText(1), plain.QueueTypeText);
            Assert.Equal(2, mine[0].QueueType);
            Assert.Equal(ReservationDisplayHelper.GetQueueTypeText(2), mine[0].QueueTypeText);

            var all = reservations.GetAllWaitingReservations().Where(q => q.EquipmentId == equipmentId).ToList();
            Assert.Equal(new[] { first, second, others }, all.Select(q => q.Id));
            Assert.Equal(ReservationDisplayHelper.GetQueueTypeText(1), all[2].QueueTypeText);
        }

        [Fact]
        public void 歷史紀錄_只看自己的已完成與已取消_讀取不刪資料()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var completed = InsertReservation(equipmentId, User, ReservationStatus.Completed, now.AddHours(-3), now.AddHours(-3), endTime: now.AddHours(-2));
            var cancelled = InsertReservation(equipmentId, User, ReservationStatus.Cancelled, now.AddHours(-1), now.AddHours(-1));
            var oldCompleted = InsertReservation(equipmentId, User, ReservationStatus.Completed, now.AddDays(-40), now.AddDays(-40), endTime: now.AddDays(-40));
            var oldScheduled = InsertReservation(equipmentId, User, ReservationStatus.Scheduled, now.AddDays(-40), now.AddDays(-40),
                reservedStart: Second(now.AddDays(5)), reservedEnd: Second(now.AddDays(5).AddHours(1)));
            var othersOld = InsertReservation(equipmentId, Other, ReservationStatus.Cancelled, now.AddDays(-40), now.AddDays(-40));

            var history = reservations.GetHistoryReservations(User);

            // 依預約時間新到舊；不含未來預約。
            Assert.Equal(new[] { cancelled, completed, oldCompleted }, history.Select(h => h.Id));
            var cancelledItem = history[0];
            Assert.Equal("並行測試設備", cancelledItem.EquipmentName);
            Assert.Equal(User, cancelledItem.UserId);
            Assert.Equal(now.AddHours(-1), cancelledItem.StartTime);
            Assert.Null(cancelledItem.EndTime);
            Assert.Equal(now.AddHours(-1), cancelledItem.ReservationTime);
            Assert.Equal(ReservationDisplayHelper.GetStatusText((int)ReservationStatus.Cancelled), cancelledItem.StatusText);
            Assert.Equal(ReservationDisplayHelper.GetStatusCssClass((int)ReservationStatus.Cancelled), cancelledItem.StatusCssClass);
            Assert.Equal(now.AddHours(-2), history[1].EndTime);

            // 指定 since 時只顯示該時間之後的紀錄（「我的預約」用最近一個月）。
            Assert.Equal(new[] { cancelled, completed }, reservations.GetHistoryReservations(User, since: now.AddDays(-30)).Select(h => h.Id));

            // 讀取不會改資料：一個月前的紀錄都還在資料庫裡，不指定 since 仍查得到。
            Assert.Equal(new[] { cancelled, completed, oldCompleted }, reservations.GetHistoryReservations(User).Select(h => h.Id));
            foreach (var id in new[] { oldCompleted, oldScheduled, othersOld })
            {
                Assert.Equal(1, TestDatabase.Scalar($"SELECT COUNT(*) FROM Reservations WHERE Id = {id} AND @EquipmentId > 0", equipmentId));
            }
        }

        [Fact]
        public void 保留名額統計與設備預約鏈_結果正確()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 3, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var now = TaiwanNow;
            var slot = Second(now.Date.AddDays(3).AddHours(10));

            var a = InsertReservation(equipmentId, User, ReservationStatus.Scheduled, slot, now, reservedStart: slot, reservedEnd: slot.AddHours(1), durationMinutes: 60);
            var b = InsertReservation(equipmentId, Other, ReservationStatus.ScheduledQueueExpected, slot, now, reservedStart: slot.AddMinutes(30), reservedEnd: slot.AddMinutes(90), durationMinutes: 60);
            InsertReservation(equipmentId, "rq_c", ReservationStatus.Cancelled, slot, now, reservedStart: slot, reservedEnd: slot.AddHours(1), durationMinutes: 60);
            InsertReservation(equipmentId, "rq_d", ReservationStatus.Scheduled, slot, now, reservedStart: slot.AddHours(1), reservedEnd: slot.AddHours(2), durationMinutes: 60);

            // 時段 10:00~11:00：a、b 重疊（取消的不算；11:00 開始的只碰到邊界，不算重疊）。
            Assert.Equal(2, reservations.GetReservedCapacityCount(equipmentId, slot, slot.AddHours(1)));
            // 排除 a 自己。
            Assert.Equal(1, reservations.GetReservedCapacityCount(equipmentId, slot, slot.AddHours(1), excludeReservationId: a));
            // 完全不重疊的時段。
            Assert.Equal(0, reservations.GetReservedCapacityCount(equipmentId, slot.AddHours(5), slot.AddHours(6)));

            var active = InsertReservation(equipmentId, User, ReservationStatus.InProgress, now.AddMinutes(-5), now.AddMinutes(-5));
            var queued = InsertQueue(equipmentId, Other, now, position: 1);

            var chain = reservations.GetEquipmentReservationChain(equipmentId);
            Assert.Equal(equipmentId, chain.EquipmentId);
            Assert.Equal("並行測試設備", chain.EquipmentName);
            Assert.Equal(new[] { a, b }, chain.ScheduledReservations.Take(2).Select(r => r.Id));
            Assert.Equal(3, chain.ScheduledReservations.Count);
            Assert.Equal(new[] { active }, chain.ActiveReservations.Select(r => r.Id));
            Assert.Equal(new[] { queued }, chain.WaitingReservations.Select(r => r.Id));

            // 設備不存在：只回設備編號，清單都是空的。
            var missing = reservations.GetEquipmentReservationChain(250);
            Assert.Equal(250, missing.EquipmentId);
            Assert.Equal(string.Empty, missing.EquipmentName);
            Assert.Empty(missing.ScheduledReservations);
            Assert.Empty(missing.ActiveReservations);
            Assert.Empty(missing.WaitingReservations);
        }
    }
}
