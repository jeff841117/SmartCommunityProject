using System.Collections.Concurrent;

namespace SmartCommunity.SharedKernel.Audit
{
    // AdminActionCatalog：管理者操作紀錄的「操作類型 / 目標類型 → 中文名稱」對照表。
    //
    // 為什麼需要：
    // 以前對照寫死在一個 switch，只有預約的 4 種操作。第 4 階段每個新模組都有自己的操作，
    // 如果都擠回 SharedKernel 改 switch，SharedKernel 就得認識每個模組。
    // 改成各模組在自己的 AddXxxModule() 裡呼叫 RegisterAction / RegisterTarget 登記，SharedKernel 只負責查表。
    //
    // 數值區段（避免不同模組撞號，見 docs/PHASE4_NEW_MODULES_PLAN.md）：
    //   預約 1～99、住戶 100～199、公告 200～299、快遞 300～399、帳單 400～499。
    // 資料表只存數字，所以既有紀錄不受影響；查不到名稱的數字顯示「未知操作」「未知目標」。
    //
    // 登記可以重複呼叫（每個測試主機都會跑一次 AddXxxModule），名稱相同就略過；
    // 同一個數字登記成不同名稱代表撞號，直接丟例外，讓網站啟動時就發現。
    public static class AdminActionCatalog
    {
        private static readonly ConcurrentDictionary<int, string> Actions = new();
        private static readonly ConcurrentDictionary<int, string> Targets = new();

        // 預約模組既有的操作。AdminActionLogService 裡寫入這些紀錄的方法也還在 SharedKernel，所以一起放這裡。
        static AdminActionCatalog()
        {
            RegisterAction((int)AdminActionType.ForceEndUsage, "強制結束使用");
            RegisterAction((int)AdminActionType.ForceCancelScheduledReservation, "取消未來預約");
            RegisterAction((int)AdminActionType.ForceRescheduleScheduledReservation, "調整未來預約時段");
            RegisterAction((int)AdminActionType.ForceCancelQueue, "移除排隊紀錄");

            RegisterTarget((int)AdminActionTargetType.Reservation, "預約");
            RegisterTarget((int)AdminActionTargetType.WaitingQueue, "排隊");
        }

        public static void RegisterAction(int value, string text) => Register(Actions, value, text, "操作類型");

        public static void RegisterTarget(int value, string text) => Register(Targets, value, text, "目標類型");

        public static string GetActionText(int value) => Actions.TryGetValue(value, out var text) ? text : "未知操作";

        public static string GetTargetText(int value) => Targets.TryGetValue(value, out var text) ? text : "未知目標";

        // 篩選下拉選單用：依數值排序，所以同一個模組的選項會排在一起。
        public static List<AdminActionFilterOption> GetActionOptions() => ToOptions(Actions);

        public static List<AdminActionFilterOption> GetTargetOptions() => ToOptions(Targets);

        private static void Register(ConcurrentDictionary<int, string> map, int value, string text, string kind)
        {
            var existing = map.GetOrAdd(value, text);
            if (existing != text)
            {
                throw new InvalidOperationException($"{kind} {value} 已經登記為「{existing}」，不能再登記成「{text}」，請確認模組的數值區段。");
            }
        }

        private static List<AdminActionFilterOption> ToOptions(ConcurrentDictionary<int, string> map)
        {
            return map
                .OrderBy(pair => pair.Key)
                .Select(pair => new AdminActionFilterOption { Value = pair.Key, Text = pair.Value })
                .ToList();
        }
    }
}
