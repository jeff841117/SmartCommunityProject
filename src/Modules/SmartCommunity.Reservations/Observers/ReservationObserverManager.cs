using System.Collections.Concurrent;

namespace SmartCommunity.Reservations
{
    // ReservationObserverManager：保存「每台設備一個 ReservationSubject」的對照表，整個網站共用一份。
    //
    // 為什麼要執行緒安全：
    // 網站同時有很多請求（預約、排隊、結束使用）和背景服務在跑，可能同一時間要求同一台設備的 subject。
    // 以前用一般 Dictionary，多個執行緒同時新增時可能弄壞內部結構，或替同一台設備建出兩個 subject。
    //
    // 做法：
    // - 單例改用 Lazy<T>：.NET 保證只會建立一次，不用自己寫雙重檢查鎖。
    // - 對照表改用 ConcurrentDictionary.GetOrAdd：多執行緒同時呼叫時，最後只會有一個 subject 留下來，
    //   所有人拿到的都是同一個。（建立 subject 很便宜、也沒有副作用，所以就算建構式偶爾多跑一次也沒關係。）
    //
    // 之後若要改成由 DI 管理（AddSingleton），把 GetInstance 換成建構子注入即可，對照表邏輯不用動。
    public class ReservationObserverManager
    {
        private static readonly Lazy<ReservationObserverManager> _instance = new(() => new ReservationObserverManager());
        private readonly ConcurrentDictionary<byte, ReservationSubject> _subjects = new();

        private ReservationObserverManager()
        {
        }

        public static ReservationObserverManager GetInstance() => _instance.Value;

        // 和 GetOrCreateSubject 相同，保留這個名稱給既有呼叫端使用。
        public ReservationSubject GetSubject(byte equipmentId) => GetOrCreateSubject(equipmentId);

        // ObserverManager 只負責「保存與提供 subject」，設備狀態資料由外部（EquipmentStateNotifier）提供。
        public ReservationSubject GetOrCreateSubject(byte equipmentId)
        {
            return _subjects.GetOrAdd(equipmentId, CreateSubject);
        }

        // 新設備第一次被用到時建立 subject，並掛上預設的觀察者。
        // 要新增其他觀察者（例如即時推播），在這裡 Attach。
        private static ReservationSubject CreateSubject(byte equipmentId)
        {
            var subject = new ReservationSubject
            {
                EquipmentId = equipmentId
            };
            subject.Attach(new QueueUpdateObserver());
            return subject;
        }
    }
}
