namespace SmartCommunity.Billing
{
    // 註冊帳單模組。Program.cs 只要呼叫 builder.Services.AddBillingModule()。
    // 依賴的 IHouseholdDirectory 由 Identity 模組（AddIdentityModule）註冊。
    public static class BillingModuleServiceCollectionExtensions
    {
        public static IServiceCollection AddBillingModule(this IServiceCollection services)
        {
            services.AddScoped<BillRepository>();
            services.AddScoped<BillService>();

            // 啟動時就登記操作紀錄的中文名稱：操作紀錄頁的篩選選單才有「批次產生帳單」等項目。
            BillAuditCodes.RegisterNames();
            return services;
        }
    }
}
