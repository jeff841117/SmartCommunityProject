using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 第 1 階段的核心驗收：同時操作時，名額不可以被超賣，同一個人也不可以被重複建立預約或補位。
    // 這些測試會清空測試資料庫的預約資料，所以放在同一個 collection，避免彼此並行互相干擾。
    [Collection("Database")]
    public class ReservationConcurrencyTests
    {
        private const string InProgressCountSql =
            "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = 1";
        private const string WaitingCountSql =
            "SELECT COUNT(*) FROM WaitingQueue WHERE EquipmentId = @EquipmentId";

        [Fact]
        public async Task 二十人同時搶一個名額_只會有一人開始使用_其餘依序排隊()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);

            var results = await TestDatabase.RunConcurrently(20, index =>
            {
                var (reservations, _) = TestDatabase.CreateRepositories();
                return reservations.CreateReservation(equipmentId, $"concurrency_user_{index:00}");
            });

            Assert.All(results, result => Assert.True(result.Success, result.Message));
            Assert.Equal(1, TestDatabase.Scalar(InProgressCountSql, equipmentId));
            Assert.Equal(19, TestDatabase.Scalar(WaitingCountSql, equipmentId));

            // 排隊順位必須是 1~19 且不重複；順位重複代表「COUNT + 1」在並行時算錯。
            Assert.Equal(19, TestDatabase.Scalar(
                "SELECT COUNT(DISTINCT Position) FROM WaitingQueue WHERE EquipmentId = @EquipmentId", equipmentId));
        }

        [Fact]
        public async Task 同一人連點十次_最多只會留下一筆紀錄()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 3);

            await TestDatabase.RunConcurrently(10, _ =>
            {
                var (reservations, _) = TestDatabase.CreateRepositories();
                return reservations.CreateReservation(equipmentId, "double_click_user");
            });

            var total = TestDatabase.Scalar(InProgressCountSql, equipmentId)
                        + TestDatabase.Scalar(WaitingCountSql, equipmentId);
            Assert.Equal(1, total);
        }

        [Fact]
        public async Task 空出一個名額時同時觸發十次補位_只會補上一人()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);

            // 先排出：1 人使用中、5 人排隊。
            var (setup, _) = TestDatabase.CreateRepositories();
            for (var i = 0; i < 6; i++)
            {
                Assert.True(setup.CreateReservation(equipmentId, $"queue_user_{i}").Success);
            }
            Assert.Equal(1, TestDatabase.Scalar(InProgressCountSql, equipmentId));
            Assert.Equal(5, TestDatabase.Scalar(WaitingCountSql, equipmentId));

            // 模擬使用者剛好結束使用：名額空出 1 個。
            TestDatabase.Execute(
                "UPDATE Reservations SET Status = 2, EndTime = SYSDATETIME() WHERE EquipmentId = @EquipmentId AND Status = 1",
                equipmentId);

            // 取消、結束、背景服務可能同時觸發補位。
            await TestDatabase.RunConcurrently(10, _ =>
            {
                var (_, queues) = TestDatabase.CreateRepositories();
                queues.ProcessEquipmentQueue(equipmentId);
                return true;
            });

            Assert.Equal(1, TestDatabase.Scalar(InProgressCountSql, equipmentId));
            Assert.Equal(4, TestDatabase.Scalar(WaitingCountSql, equipmentId));
        }
    }

    [CollectionDefinition("Database", DisableParallelization = true)]
    public class DatabaseCollection
    {
    }
}
