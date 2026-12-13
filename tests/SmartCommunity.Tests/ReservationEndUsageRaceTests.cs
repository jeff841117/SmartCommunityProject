using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace SmartCommunity.Tests
{
    // 結束使用、管理員強制結束的「同時結束」回歸測試。
    //
    // 曾經的錯誤：程式先查「這筆還是使用中嗎」，再用只有 WHERE Id 的 UPDATE 改成已完成。
    // 查完到更新之間如果別人先結束了（會員自己、管理員、背景服務），後面這個 UPDATE 仍會成功，
    // 蓋掉已完成紀錄的結束時間與結束者，紀錄可能記錯人。
    //
    // 測試做法：訂閱 SqlClient 的診斷事件，在「結束使用的 UPDATE 要送出前」的那一刻，
    // 用另一條連線先把同一筆改成已完成（模擬別人搶先），再看程式會不會蓋掉它。
    // 之後若新增其他「先查再改」的流程，可以用同一個 SimulateCompetitorBeforeUpdate 檢查。
    [Collection("Database")]
    public class ReservationEndUsageRaceTests
    {
        private static readonly DateTime CompetitorEndTime = new(2001, 1, 1, 8, 0, 0);

        [Fact]
        public void 會員結束使用時_別人已先結束_要回傳失敗且不覆蓋結束紀錄()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var id = InsertInProgress(equipmentId, "race_me");

            bool ended;
            using (SimulateCompetitorBeforeUpdate(id))
            {
                ended = reservations.EndUsage(id, "race_me");
            }

            Assert.False(ended);
            Assert.Equal(CompetitorEndTime, (DateTime)Scalar("SELECT EndTime FROM Reservations WHERE Id = @Id", id)!);
        }

        [Fact]
        public void 管理員強制結束時_別人已先結束_要回傳失敗且不覆蓋結束者()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1, availableMinutes: 60);
            var (reservations, _) = TestDatabase.CreateRepositories();
            var id = InsertInProgress(equipmentId, "race_me");

            bool ended;
            using (SimulateCompetitorBeforeUpdate(id))
            {
                ended = reservations.ForceEndUsage(id, managerUserId: 9);
            }

            Assert.False(ended);
            Assert.Equal(CompetitorEndTime, (DateTime)Scalar("SELECT EndTime FROM Reservations WHERE Id = @Id", id)!);
            // 搶先結束的是會員自己（EndedByType 為 NULL），不可以被改成「管理者 9 結束」。
            Assert.Null(Scalar("SELECT EndedByType FROM Reservations WHERE Id = @Id", id));
            Assert.Null(Scalar("SELECT EndedByUserId FROM Reservations WHERE Id = @Id", id));
        }

        // ── 輔助方法 ──

        private static int InsertInProgress(byte equipmentId, string userId)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status)
                OUTPUT INSERTED.Id
                VALUES (@EquipmentId, @UserId, SYSDATETIME(), SYSDATETIME(), @Status)", connection);
            command.Parameters.AddWithValue("@EquipmentId", equipmentId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@Status", (int)ReservationStatus.InProgress);
            return (int)command.ExecuteScalar()!;
        }

        private static object? Scalar(string sql, int id)
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Id", id);
            var value = command.ExecuteScalar();
            return value == DBNull.Value ? null : value;
        }

        // 在程式送出「把這筆預約改成已完成」的 UPDATE 之前，先用另一條連線搶先結束同一筆（只做一次）。
        // 回傳的物件 Dispose 時，會同時取消「所有診斷來源」與「SqlClient 事件」兩層訂閱，不影響其他測試。
        private static IDisposable SimulateCompetitorBeforeUpdate(int reservationId)
        {
            var observer = new ListenerObserver(reservationId);
            observer.Root = DiagnosticListener.AllListeners.Subscribe(observer);
            return observer;
        }

        private sealed class ListenerObserver : IObserver<DiagnosticListener>, IDisposable
        {
            private readonly int _reservationId;
            private readonly List<IDisposable> _subscriptions = new();

            public ListenerObserver(int reservationId) => _reservationId = reservationId;

            public void OnNext(DiagnosticListener listener)
            {
                if (listener.Name == "SqlClientDiagnosticListener")
                {
                    _subscriptions.Add(listener.Subscribe(new CommandObserver(_reservationId)));
                }
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }
            public IDisposable? Root { get; set; }

            public void Dispose()
            {
                Root?.Dispose();
                _subscriptions.ForEach(s => s.Dispose());
            }
        }

        private sealed class CommandObserver : IObserver<KeyValuePair<string, object?>>
        {
            private readonly int _reservationId;
            private bool _fired;

            public CommandObserver(int reservationId) => _reservationId = reservationId;

            public void OnNext(KeyValuePair<string, object?> evt)
            {
                if (_fired || evt.Key != "Microsoft.Data.SqlClient.WriteCommandBefore")
                {
                    return;
                }

                if (evt.Value?.GetType().GetProperty("Command")?.GetValue(evt.Value) is not SqlCommand command
                    || !command.CommandText.Contains("UPDATE Reservations")
                    || !command.CommandText.Contains("EndTime"))
                {
                    return;
                }

                var idParameter = command.Parameters.Cast<SqlParameter>()
                    .FirstOrDefault(p => p.ParameterName.TrimStart('@') == "Id");
                if (idParameter == null || Convert.ToInt32(idParameter.Value) != _reservationId)
                {
                    return;
                }

                _fired = true;
                using var connection = new SqlConnection(TestDatabase.ConnectionString);
                connection.Open();
                using var competitor = new SqlCommand(@"
                    UPDATE Reservations
                    SET Status = @Completed, EndTime = @EndTime, EndedByType = NULL, EndedByUserId = NULL
                    WHERE Id = @Id", connection);
                competitor.Parameters.AddWithValue("@Completed", (int)ReservationStatus.Completed);
                competitor.Parameters.Add("@EndTime", System.Data.SqlDbType.DateTime2).Value = CompetitorEndTime;
                competitor.Parameters.AddWithValue("@Id", _reservationId);
                // 搶先的 UPDATE 在主程式命令送出前、同一個執行緒上同步執行。現在結束使用沒有交易，不會互卡；
                // 若之後結束使用改成在交易內執行（或 SELECT 加鎖），這裡會等主程式的鎖而卡住，
                // 那時要改成在 SELECT 之後插入。設短逾時，卡住時 5 秒就失敗，而不是等 30 秒。
                competitor.CommandTimeout = 5;
                competitor.ExecuteNonQuery();
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }
        }
    }
}
