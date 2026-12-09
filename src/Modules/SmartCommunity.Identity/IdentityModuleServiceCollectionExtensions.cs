using SmartCommunity.Identity.Households;
using SmartCommunity.SharedKernel.Households;

namespace SmartCommunity.Identity
{
    // 註冊帳號模組（帳號、登入驗證、忘記密碼）。Program.cs 只要呼叫 builder.Services.AddIdentityModule(builder.Configuration)。
    // 模組內新增 Repository / Service 時，在這裡註冊即可。
    public static class IdentityModuleServiceCollectionExtensions
    {
        public static IServiceCollection AddIdentityModule(this IServiceCollection services, IConfiguration configuration)
        {
            // 忘記密碼寄信設定：appsettings 的 PasswordResetEmail 區段。
            services.Configure<PasswordResetEmailOptions>(configuration.GetSection("PasswordResetEmail"));

            // 記憶體快取：忘記密碼驗證碼的錯誤次數、登入狀態快取（AuthStateCache）都用它。重複呼叫不會建立第二份。
            services.AddMemoryCache();

            services.AddScoped<AccountRepository>();
            services.AddScoped<PasswordResetEmailBridge>();     // 串接密碼重設寄信流程
            services.AddScoped<AccountService>();

            // 住戶／房號（第 4 階段模組一）。HouseholdService 同時以 IHouseholdDirectory 提供給其他模組查詢戶別，
            // 兩個名稱拿到的是同一個請求內的同一份物件。
            services.AddScoped<HouseholdRepository>();
            services.AddScoped<HouseholdService>();
            services.AddScoped<IHouseholdDirectory>(provider => provider.GetRequiredService<HouseholdService>());
            HouseholdAuditCodes.RegisterNames();

            // 忘記密碼寄信改在背景處理（見 PasswordResetEmailQueue 的說明）。佇列整個網站共用一份，所以是 Singleton。
            services.AddSingleton<PasswordResetEmailQueue>();
            services.AddHostedService<PasswordResetEmailWorker>();

            return services;
        }
    }
}
