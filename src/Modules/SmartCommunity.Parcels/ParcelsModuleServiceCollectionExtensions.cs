namespace SmartCommunity.Parcels
{
    // 註冊快遞模組。Program.cs 只要呼叫 builder.Services.AddParcelsModule()。
    // 依賴的 IHouseholdDirectory 由 Identity 模組（AddIdentityModule）註冊。
    public static class ParcelsModuleServiceCollectionExtensions
    {
        public static IServiceCollection AddParcelsModule(this IServiceCollection services)
        {
            services.AddScoped<ParcelRepository>();
            services.AddScoped<ParcelService>();

            // 啟動時就登記操作紀錄的中文名稱：操作紀錄頁的篩選選單才有「登記代收快遞」等項目。
            ParcelAuditCodes.RegisterNames();
            return services;
        }
    }
}
