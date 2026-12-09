using SmartCommunity.Web.Models;
using System.Diagnostics;

namespace SmartCommunity.Tests
{
    [Collection("Database")]
    public class EquipmentLockTests
    {
        private const string InProgressCountSql =
            "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = 1";

        // 可重入壞掉時，到點流轉內部呼叫補位會「自己等自己」15 秒後失敗，而且失敗是靜默的。
        // 這個測試確保同一執行緒重複拿同一台設備的鎖會立刻成功。
        [Fact]
        public void 同一執行緒重複取得同一台設備的鎖_會立即成功不會卡住()
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            var stopwatch = Stopwatch.StartNew();

            using (EquipmentLock.Acquire(dbManager, 201))
            {
                Assert.True(EquipmentLock.IsHeldByCurrentThread(201));
                using (EquipmentLock.Acquire(dbManager, 201))
                {
                    Assert.True(EquipmentLock.IsHeldByCurrentThread(201));
                }

                // 內層釋放後，外層仍然持有鎖。
                Assert.True(EquipmentLock.IsHeldByCurrentThread(201));
            }

            Assert.False(EquipmentLock.IsHeldByCurrentThread(201));
            Assert.True(stopwatch.ElapsedMilliseconds < 5000, $"取得可重入鎖花了 {stopwatch.ElapsedMilliseconds} 毫秒");
        }

        [Fact]
        public async Task 另一條流程在鎖釋放前拿不到同一台設備的鎖()
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            var secondAcquired = false;

            using (EquipmentLock.Acquire(dbManager, 202))
            {
                var second = Task.Factory.StartNew(() =>
                {
                    using (EquipmentLock.Acquire(dbManager, 202))
                    {
                        secondAcquired = true;
                    }
                }, TaskCreationOptions.LongRunning);

                // 持有鎖的期間，另一條流程應該一直在等。
                await Task.Delay(1000);
                Assert.False(secondAcquired);
            }

            // 釋放後，另一條流程很快就能拿到。
            await Task.WhenAny(Task.Delay(5000), Task.Run(async () => { while (!secondAcquired) await Task.Delay(20); }));
            Assert.True(secondAcquired);
        }

        // 補位和「取消排隊」同時發生：被取消的人不可以被補上，名額也不可超賣。
        [Fact]
        public async Task 補位與取消排隊同時發生_被取消的人不會被補上()
        {
            var equipmentId = TestDatabase.ResetAndCreateEquipment(maxUsers: 1);
            var (setup, _) = TestDatabase.CreateRepositories();
            for (var i = 0; i < 4; i++)
            {
                Assert.True(setup.CreateReservation(equipmentId, $"cancel_race_user_{i}").Success);
            }

            // 排第 1 位的是 cancel_race_user_1。
            var firstQueueId = TestDatabase.Scalar(
                "SELECT Id FROM WaitingQueue WHERE EquipmentId = @EquipmentId AND UserId = 'cancel_race_user_1'", equipmentId);

            TestDatabase.Execute(
                "UPDATE Reservations SET Status = 2, EndTime = SYSDATETIME() WHERE EquipmentId = @EquipmentId AND Status = 1",
                equipmentId);

            var results = await TestDatabase.RunConcurrently(6, index =>
            {
                var (_, queues) = TestDatabase.CreateRepositories();
                if (index == 0)
                {
                    return queues.CancelQueue(firstQueueId, "cancel_race_user_1");
                }

                queues.ProcessEquipmentQueue(equipmentId);
                return true;
            });

            Assert.Equal(1, TestDatabase.Scalar(InProgressCountSql, equipmentId));

            var cancelSucceeded = results[0];
            var cancelledUserInProgress = TestDatabase.Scalar(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = 1 AND UserId = 'cancel_race_user_1'",
                equipmentId);

            // 取消成功 → 他不能是使用中；取消失敗 → 代表補位先完成，他已經是使用中。兩者只能其一。
            Assert.Equal(cancelSucceeded ? 0 : 1, cancelledUserInProgress);
        }
    }
}
