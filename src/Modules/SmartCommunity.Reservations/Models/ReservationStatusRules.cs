namespace SmartCommunity.Reservations
{
    // 預約狀態流轉規則：「哪個狀態可以做哪件事」集中寫在這裡，各流程照這份判斷，不要各自寫一套。
    //
    // 狀態流轉一覽（→ 後面是會觸發的流程）：
    //
    //   立即預約有名額 ─────────────────────────────→ 使用中 InProgress
    //   立即預約沒名額 ─────────────────────────────→ （只有排隊紀錄，輪到時新增一筆使用中）
    //   建立未來預約 ───────────────────────────────→ 已預約 Scheduled／預約但預估要排隊 ScheduledQueueExpected
    //   已預約 ─ 到點有空位（背景服務）────────────→ 使用中
    //   已預約 ─ 到點額滿（背景服務）──────────────→ 排隊中 Waiting（同時寫入排隊紀錄，同一個交易）
    //   排隊中 ─ 輪到且有名額（補位）──────────────→ 使用中
    //   使用中 ─ 結束使用／時間到（背景服務）───────→ 已完成 Completed
    //   已預約、使用中 ─ 使用者取消 ─────────────────→ 已取消 Cancelled
    //   排隊中 ─ 使用者或管理者取消（走取消排隊流程）→ 已取消（排隊紀錄一起刪除，同一個交易）
    //   已完成、已取消 ──────────────────────────────→ 不再變動（歷史紀錄）
    //
    // SQL 裡的狀態條件（例如 UPDATE ... WHERE Status IN (...)）也要和這份規則一致：
    // 寫進 WHERE 是為了並行安全（讀到更新之間狀態可能被別人改掉），判斷「該不該做」則以這裡為準。
    // 之後若新增狀態：先在這裡決定它屬於哪一類，再到各流程的 SQL 補上條件。
    public static class ReservationStatusRules
    {
        // 還沒開始的未來預約（會佔用未來時段的保留名額）。
        public static bool IsUpcoming(ReservationStatus status) =>
            status is ReservationStatus.Scheduled or ReservationStatus.ScheduledQueueExpected;

        // 已經結束的紀錄：不能再取消、結束或改成其他狀態。
        public static bool IsFinished(ReservationStatus status) =>
            status is ReservationStatus.Completed or ReservationStatus.Cancelled;

        // 使用者可以直接把這筆預約改成已取消（不用經過排隊流程）。
        public static bool CanCancelDirectly(ReservationStatus status) =>
            IsUpcoming(status) || status == ReservationStatus.InProgress;

        // 排隊中的預約要走「取消排隊」流程：排隊紀錄、順位、原預約要一起處理。
        public static bool CancelGoesThroughQueue(ReservationStatus status) =>
            status == ReservationStatus.Waiting;

        // 只有使用中可以結束使用（使用者自己結束或管理者強制結束）。
        public static bool CanEndUsage(ReservationStatus status) =>
            status == ReservationStatus.InProgress;
    }
}
