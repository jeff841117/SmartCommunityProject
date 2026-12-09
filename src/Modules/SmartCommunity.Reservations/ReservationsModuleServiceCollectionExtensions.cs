namespace SmartCommunity.Reservations
{
    // 註冊預約模組（設備、預約、排隊、觀察者、背景到期檢查）。Program.cs 只要呼叫 builder.Services.AddReservationsModule()。
    // 模組內新增 Repository / Service 時，在這裡註冊即可。
    public static class ReservationsModuleServiceCollectionExtensions
    {
        public static IServiceCollection AddReservationsModule(this IServiceCollection services)
        {
            // 資料存取：每個請求一份。
            services.AddScoped<EquipmentRepository>();
            services.AddScoped<ReservationRepository>();
            services.AddScoped<QueueRepository>();

            services.AddScoped<EquipmentStateNotifier>();           // 通知設備狀態變化（觀察者）
            services.AddScoped<QueueProcessingCoordinator>();       // 協調排隊遞補

            // 業務流程。
            services.AddScoped<EquipmentService>();
            services.AddScoped<ReservationService>();
            services.AddScoped<QueueService>();
            services.AddScoped<FutureReservationPlanningService>();

            // 背景服務：固定時間檢查是否有過期預約需要自動結束。
            services.AddHostedService<ExpiredReservationCheckerService>();

            return services;
        }
    }
}
