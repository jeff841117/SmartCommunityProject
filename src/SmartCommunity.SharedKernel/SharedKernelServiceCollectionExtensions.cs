using Microsoft.Extensions.DependencyInjection;
using SmartCommunity.SharedKernel.Audit;
using SmartCommunity.SharedKernel.Data;
using SmartCommunity.SharedKernel.Time;

namespace SmartCommunity.SharedKernel
{
    // 註冊 SharedKernel 的共用服務。Program.cs 只要呼叫 builder.Services.AddSharedKernel()。
    // 之後 SharedKernel 加了新的共用服務，在這裡註冊即可，Program.cs 不用改。
    public static class SharedKernelServiceCollectionExtensions
    {
        public static IServiceCollection AddSharedKernel(this IServiceCollection services)
        {
            // 資料庫連線：每個請求一份（連線字串讀 ConnectionStrings:Default）。
            services.AddScoped<DBmanager>();

            // 台灣時間來源：TimeProvider 是 .NET 內建的時間抽象，TaiwanClock 負責換算成台灣時間。
            // 兩者都是單例；測試時可以換成假的 TimeProvider 來指定「現在」。
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<TaiwanClock>();

            // 管理者操作紀錄（稽核）。
            services.AddScoped<AdminActionLogRepository>();
            services.AddScoped<AdminActionLogService>();

            return services;
        }
    }
}
