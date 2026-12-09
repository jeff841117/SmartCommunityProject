using SmartCommunity.Web.Models;
using Xunit;

namespace SmartCommunity.Tests
{
    // 觀察者管理器的執行緒安全測試（不需要資料庫）。
    // 管理器是全站共用的單例，這裡用 200 以上的設備編號，避免和其他測試用到的設備撞在一起。
    public class ReservationObserverTests
    {
        [Fact]
        public async Task 同時取得同一台設備的subject_全部拿到同一個()
        {
            var manager = ReservationObserverManager.GetInstance();
            const byte equipmentId = 201;

            // 用 Barrier 讓所有工作盡量在同一瞬間開始搶。
            const int workers = 32;
            using var barrier = new Barrier(workers);
            var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
            {
                barrier.SignalAndWait();
                return manager.GetOrCreateSubject(equipmentId);
            }));

            var subjects = await Task.WhenAll(tasks);

            Assert.All(subjects, s => Assert.Same(subjects[0], s));
            Assert.Same(subjects[0], manager.GetSubject(equipmentId));
            Assert.Equal(equipmentId, subjects[0].EquipmentId);
        }

        [Fact]
        public async Task 同時更新狀態與增減觀察者_不出錯且觀察者看到完整的一次更新()
        {
            var subject = ReservationObserverManager.GetInstance().GetOrCreateSubject(202);
            var checker = new ConsistencyObserver();
            subject.Attach(checker);

            try
            {
                // 每次更新都讓「使用人數 = 排隊人數」，觀察者只要看到不相等，就代表看到兩次更新混在一起。
                var updaters = Enumerable.Range(1, 8).Select(n => Task.Run(() =>
                {
                    for (var i = 0; i < 200; i++)
                    {
                        var count = (n * 7 + i) % 5;
                        var queue = Enumerable.Range(0, count).Select(_ => new WaitingQueue()).ToList();
                        subject.UpdateState(count, queue);
                    }
                }));

                // 同時不斷新增、移除觀察者；以前的 List + foreach 會丟出「集合已修改」例外。
                var churn = Task.Run(() =>
                {
                    for (var i = 0; i < 500; i++)
                    {
                        var temp = new ConsistencyObserver();
                        subject.Attach(temp);
                        subject.Detach(temp);
                    }
                });

                await Task.WhenAll(updaters.Append(churn));

                Assert.Equal(8 * 200, checker.Calls);
                Assert.Equal(0, checker.Mismatches);
                // 預設的 QueueUpdateObserver 有把排隊位置編成 1、2、3…
                Assert.Equal(Enumerable.Range(1, subject.WaitingQueue.Count), subject.WaitingQueue.Select(q => q.Position));
            }
            finally
            {
                subject.Detach(checker);
            }
        }

        private sealed class ConsistencyObserver : IReservationObserver
        {
            public int Calls;
            public int Mismatches;

            public void Update(ReservationSubject subject)
            {
                Interlocked.Increment(ref Calls);
                if (subject.CurrentUsers != subject.WaitingQueue.Count)
                {
                    Interlocked.Increment(ref Mismatches);
                }
            }
        }
    }
}
