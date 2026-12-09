namespace SmartCommunity.Reservations
{
    // ReservationSubject：一台設備的「被觀察對象」，保存目前使用人數與排隊清單，狀態變了就通知觀察者。
    //
    // 執行緒安全：
    // 同一台設備可能同時有好幾個請求在更新狀態。如果不加鎖，可能 A 寫入使用人數、B 寫入排隊清單，
    // 觀察者收到的是兩個請求混在一起的狀態；觀察者清單在通知途中被新增或移除，也會讓 foreach 丟出例外。
    // 所以：
    // - 更新狀態一律透過 UpdateState，「寫入狀態 + 通知觀察者」在同一把鎖裡完成，
    //   觀察者一定看到某一次完整的更新。
    // - Attach / Detach 也在同一把鎖裡做，通知時不會遇到清單被改。
    //
    // 注意：觀察者的 Update 是在鎖裡執行的，應保持簡短，不要在裡面再回頭更新同一台設備的狀態
    // 或做很慢的事（查資料庫、寄信）；需要時改成丟到背景佇列處理。
    public class ReservationSubject
    {
        private readonly object _sync = new();
        private readonly List<IReservationObserver> _observers = new();

        public byte EquipmentId { get; init; }

        // 只能透過 UpdateState 修改，避免外部分開寫入兩個欄位而產生不一致的狀態。
        // 排隊清單對外是唯讀的（IReadOnlyList），外部不能在鎖外增刪清單內容。
        public int CurrentUsers { get; private set; }
        public IReadOnlyList<WaitingQueue> WaitingQueue { get; private set; } = Array.Empty<WaitingQueue>();

        public void Attach(IReservationObserver observer)
        {
            lock (_sync)
            {
                _observers.Add(observer);
            }
        }

        public void Detach(IReservationObserver observer)
        {
            lock (_sync)
            {
                _observers.Remove(observer);
            }
        }

        // 寫入最新狀態並通知所有觀察者（同一台設備的更新會一個一個依序處理）。
        public void UpdateState(int currentUsers, IReadOnlyList<WaitingQueue> waitingQueue)
        {
            lock (_sync)
            {
                CurrentUsers = currentUsers;
                WaitingQueue = waitingQueue;

                foreach (var observer in _observers)
                {
                    observer.Update(this);
                }
            }
        }
    }
}
