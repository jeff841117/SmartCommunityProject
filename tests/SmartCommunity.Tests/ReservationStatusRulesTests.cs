namespace SmartCommunity.Tests
{
    // 狀態流轉規則表的測試（不用資料庫）。
    // 用途：每個狀態能不能取消、能不能結束使用一目了然；之後新增狀態時，這裡會提醒要決定它的規則。
    public class ReservationStatusRulesTests
    {
        [Theory]
        [InlineData(ReservationStatus.Scheduled, true, false, false)]
        [InlineData(ReservationStatus.ScheduledQueueExpected, true, false, false)]
        [InlineData(ReservationStatus.InProgress, true, false, true)]
        [InlineData(ReservationStatus.Waiting, false, true, false)]
        [InlineData(ReservationStatus.Completed, false, false, false)]
        [InlineData(ReservationStatus.Cancelled, false, false, false)]
        public void 各狀態可以做的事(ReservationStatus status, bool cancelDirectly, bool cancelThroughQueue, bool endUsage)
        {
            Assert.Equal(cancelDirectly, ReservationStatusRules.CanCancelDirectly(status));
            Assert.Equal(cancelThroughQueue, ReservationStatusRules.CancelGoesThroughQueue(status));
            Assert.Equal(endUsage, ReservationStatusRules.CanEndUsage(status));
        }

        [Fact]
        public void 每個狀態都有歸類_新增狀態時要先決定規則()
        {
            // 每個狀態至少要屬於一類（可直接取消、走排隊取消、已結束），否則代表新增了狀態卻沒決定它的規則。
            foreach (var status in Enum.GetValues<ReservationStatus>())
            {
                var classified = ReservationStatusRules.CanCancelDirectly(status)
                    || ReservationStatusRules.CancelGoesThroughQueue(status)
                    || ReservationStatusRules.IsFinished(status);
                Assert.True(classified, $"狀態 {status} 沒有在 ReservationStatusRules 決定規則");
            }
        }
    }
}
