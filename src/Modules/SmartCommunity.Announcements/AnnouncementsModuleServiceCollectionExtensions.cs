namespace SmartCommunity.Announcements
{
    // 註冊公告模組。Program.cs 只要呼叫 builder.Services.AddAnnouncementsModule()。
    // 依賴的 IHouseholdDirectory 由 Identity 模組（AddIdentityModule）註冊。
    public static class AnnouncementsModuleServiceCollectionExtensions
    {
        public static IServiceCollection AddAnnouncementsModule(this IServiceCollection services)
        {
            services.AddScoped<AnnouncementRepository>();
            services.AddScoped<AnnouncementService>();

            // 啟動時就登記操作紀錄的中文名稱：操作紀錄頁的篩選選單才有「新增公告」等項目。
            AnnouncementAuditCodes.RegisterNames();
            return services;
        }
    }
}
