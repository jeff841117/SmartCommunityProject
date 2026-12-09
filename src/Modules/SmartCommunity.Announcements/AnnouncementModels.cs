namespace SmartCommunity.Announcements
{
    // 公告模組的資料模型（第 4 階段模組二）。資料表欄位見 Database/Migrations/0007_AddAnnouncements.sql。

    // 公告分類。資料庫存數字，畫面顯示中文。要新增分類：在這裡加常數與 Names 的一筆，前台與後台的選單會自動出現。
    public static class AnnouncementCategories
    {
        public const int General = 1;
        public const int Maintenance = 2;
        public const int Event = 3;
        public const int Emergency = 4;

        public static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
        {
            [General] = "一般",
            [Maintenance] = "維修",
            [Event] = "活動",
            [Emergency] = "緊急"
        };

        public static string GetText(int category) => Names.TryGetValue(category, out var text) ? text : "其他";
    }

    // 後台用的狀態。不存在資料庫：由上架時間、下架時間、是否手動下架與「現在」算出來（見 AnnouncementService.GetStatus）。
    public static class AnnouncementStatuses
    {
        public const string Scheduled = "scheduled";   // 排程中：還沒到上架時間
        public const string Active = "active";         // 上架中
        public const string Ended = "ended";           // 已下架：手動下架，或已過下架時間

        public static string GetText(string status) => status switch
        {
            Scheduled => "排程中",
            Active => "上架中",
            Ended => "已下架",
            _ => "未知"
        };
    }

    // 新增 / 編輯公告的輸入。驗證都在 AnnouncementService（頁面與 API 共用同一套中文訊息）。
    public class AnnouncementInput
    {
        public string? Title { get; set; }
        public string? Content { get; set; }
        public int? Category { get; set; }
        public bool IsPinned { get; set; }
        public DateTime? PublishAt { get; set; }               // 空白代表「現在立即上架」
        public DateTime? ExpireAt { get; set; }                // 空白代表長期公告
        public List<string>? Buildings { get; set; }           // 空清單代表全體
    }

    // 後台列表與編輯用的一則公告。
    public class AnnouncementItem
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public int Category { get; set; }
        public bool IsPinned { get; set; }
        public DateTime PublishAt { get; set; }
        public DateTime? ExpireAt { get; set; }
        public bool IsWithdrawn { get; set; }
        public DateTime? WithdrawnAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<string> Buildings { get; set; } = new();

        // 下面幾個由 AnnouncementService 填入（需要「現在」才算得出狀態）。
        public string Status { get; set; } = string.Empty;
        public string StatusText => AnnouncementStatuses.GetText(Status);
        public string CategoryText => AnnouncementCategories.GetText(Category);
        public string AudienceText => AnnouncementAudience.Format(Buildings);
    }

    // 住戶看到的一則公告：只有內容本身，沒有下架、建立者這類管理資料。
    public class ResidentAnnouncement
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public int Category { get; set; }
        public bool IsPinned { get; set; }
        public DateTime PublishAt { get; set; }
        public List<string> Buildings { get; set; } = new();

        public string CategoryText => AnnouncementCategories.GetText(Category);
        public bool IsEmergency => Category == AnnouncementCategories.Emergency;
        public string AudienceText => AnnouncementAudience.Format(Buildings);
    }

    public static class AnnouncementAudience
    {
        // 沒有指定棟別是「全體住戶」，否則列出棟別，例如「A 棟、B 棟」。
        public static string Format(IReadOnlyCollection<string> buildings) =>
            buildings.Count == 0 ? "全體住戶" : string.Join("、", buildings.Select(b => $"{b} 棟"));
    }

    // 後台列表篩選。
    public class AnnouncementFilter
    {
        public string? Status { get; set; }                    // scheduled / active / ended；空白代表全部
        public string? Keyword { get; set; }                   // 標題或內容（部分相符）
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
    }

    public class PagedResult<T>
    {
        public List<T> Items { get; set; } = new();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }

        public int TotalPages => PageSize <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(TotalCount / (double)PageSize));
        public bool HasPreviousPage => Page > 1;
        public bool HasNextPage => Page < TotalPages;
    }

    // 公告模組的操作紀錄編號（200～299，見 AdminActionCatalog）。
    public static class AnnouncementAuditCodes
    {
        public const int CreateAnnouncement = 200;
        public const int UpdateAnnouncement = 201;
        public const int WithdrawAnnouncement = 202;

        public const int TargetAnnouncement = 200;

        public static void RegisterNames()
        {
            AdminActionCatalog.RegisterAction(CreateAnnouncement, "新增公告");
            AdminActionCatalog.RegisterAction(UpdateAnnouncement, "修改公告");
            AdminActionCatalog.RegisterAction(WithdrawAnnouncement, "下架公告");
            AdminActionCatalog.RegisterTarget(TargetAnnouncement, "公告");
        }
    }
}
