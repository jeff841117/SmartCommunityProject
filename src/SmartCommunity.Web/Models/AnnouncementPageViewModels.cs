namespace SmartCommunity.Web.Models
{
    // 社區公告頁（住戶）。
    public class AnnouncementBoardPageViewModel
    {
        public PagedResult<ResidentAnnouncement> Announcements { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

    // 公告管理頁（管理員）。
    public class AnnouncementManagementPageViewModel
    {
        public AnnouncementFilter Filter { get; set; } = new();
        public PagedResult<AnnouncementItem> QueryResult { get; set; } = new();
        public IReadOnlyList<string> TargetBuildings { get; set; } = Array.Empty<string>();
        public string CurrentUserName { get; set; } = string.Empty;
    }
}
