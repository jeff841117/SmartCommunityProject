namespace SmartCommunity.SharedKernel.Audit
{
    // 這是寫入資料庫用的管理者操作紀錄模型。
    public class AdminActionLogEntry
    {
        public int AdminUserId { get; set; }
        public int ActionType { get; set; }
        public int TargetType { get; set; }
        public int TargetId { get; set; }
        public string? Reason { get; set; }
    }

    // 這是列表頁顯示用的模型，已經把型別轉成中文文字。
    public class AdminActionLogListItem
    {
        public int Id { get; set; }
        public int AdminUserId { get; set; }
        public string AdminUserName { get; set; } = string.Empty;
        public int ActionType { get; set; }
        public string ActionTypeText { get; set; } = string.Empty;
        public int TargetType { get; set; }
        public string TargetTypeText { get; set; } = string.Empty;
        public int TargetId { get; set; }
        public string? Reason { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    // 操作紀錄查詢頁用的篩選條件。
    public class AdminActionLogFilter
    {
        public string? AdminKeyword { get; set; }
        public int? ActionType { get; set; }
        public int? TargetType { get; set; }
        public string? Keyword { get; set; }
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
    }

    // 查詢結果除了資料列表，還包含分頁資訊。
    public class AdminActionLogQueryResult
    {
        public List<AdminActionLogListItem> Items { get; set; } = new();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }

        public int TotalPages => PageSize <= 0
            ? 1
            : (int)Math.Ceiling(TotalCount / (double)PageSize);

        public bool HasPreviousPage => Page > 1;
        public bool HasNextPage => Page < TotalPages;
    }

    public class AdminActionFilterOption
    {
        public int Value { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    public enum AdminActionType
    {
        ForceEndUsage = 1,
        ForceCancelScheduledReservation = 2,
        ForceRescheduleScheduledReservation = 3,
        ForceCancelQueue = 4
    }

    public enum AdminActionTargetType
    {
        Reservation = 1,
        WaitingQueue = 2
    }

    // 顯示用的對照：查詢頁、CSV 匯出都透過這裡把數字轉成中文。實際對照表在 AdminActionCatalog。
    public static class AdminActionLogDisplayHelper
    {
        public static string GetActionTypeText(int actionType) => AdminActionCatalog.GetActionText(actionType);

        public static string GetTargetTypeText(int targetType) => AdminActionCatalog.GetTargetText(targetType);

        public static List<AdminActionFilterOption> GetActionTypeOptions() => AdminActionCatalog.GetActionOptions();

        public static List<AdminActionFilterOption> GetTargetTypeOptions() => AdminActionCatalog.GetTargetOptions();
    }
}
