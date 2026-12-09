using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Tests
{
    // 刪除設備的規則：用過的設備（有預約或排隊紀錄）不能刪，並回傳中文原因；沒用過的可以刪。
    [Collection("Database")]
    public class EquipmentDeleteTests
    {
        private static EquipmentService CreateService() =>
            new(new EquipmentRepository(new DBmanager(TestDatabase.ConnectionString)));

        [Fact]
        public void 有歷史預約的設備不能刪除_沒用過的設備可以刪除()
        {
            var service = CreateService();

            // 只有一筆「已完成」歷史紀錄的設備：不能刪，設備和紀錄都還在。
            var used = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            TestDatabase.Execute(@"
                INSERT INTO Reservations (EquipmentId, UserId, StartTime, EndTime, ReservationTime, Status)
                VALUES (@EquipmentId, 'del_user', DATEADD(DAY, -40, GETDATE()), DATEADD(DAY, -40, GETDATE()), DATEADD(DAY, -40, GETDATE()), 2)", used);

            var refused = service.DeleteEquipment(used);
            Assert.False(refused.Success);
            Assert.Contains("已有預約或排隊紀錄", refused.Message);
            Assert.NotNull(service.GetEquipment(used));
            Assert.Equal(1, TestDatabase.Scalar("SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId", used));

            // 只有排隊紀錄的設備也不能刪。
            var queued = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            TestDatabase.Execute(@"
                INSERT INTO WaitingQueue (EquipmentId, UserId, QueueTime, Position, QueueType, QueueStatus)
                VALUES (@EquipmentId, 'del_user', GETDATE(), 1, 1, 1)", queued);
            Assert.False(service.DeleteEquipment(queued).Success);
            Assert.NotNull(service.GetEquipment(queued));

            // 沒有任何紀錄的設備：可以刪。
            var fresh = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            var deleted = service.DeleteEquipment(fresh);
            Assert.True(deleted.Success, deleted.Message);
            Assert.Null(service.GetEquipment(fresh));

            // 不存在的設備：回傳找不到。
            Assert.False(service.DeleteEquipment(fresh).Success);
        }
    }
}
