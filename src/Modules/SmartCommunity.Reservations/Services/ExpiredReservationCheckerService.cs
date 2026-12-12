using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SmartCommunity.Reservations
{
    public class ExpiredReservationCheckerService : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<ExpiredReservationCheckerService> _logger;

        public ExpiredReservationCheckerService(IServiceProvider serviceProvider, ILogger<ExpiredReservationCheckerService> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("過期預約檢查服務已啟動");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using (var scope = _serviceProvider.CreateScope())
                    {
                        var reservationService = scope.ServiceProvider.GetRequiredService<ReservationService>();

                        // 每分鐘檢查一次過期預約
                        reservationService.AutoCompleteExpiredReservations();

                        // 保底：每分鐘把每一台設備的排隊都檢查一次。
                        // 例如未來預約保留的時段過了、或到了開放時間，名額空出來時沒有其他事件會觸發補位，
                        // 靠這裡在一分鐘內補上；正常情況沒有空位，這一步只是幾個查詢。
                        scope.ServiceProvider.GetRequiredService<QueueProcessingCoordinator>().ProcessAllQueues();
                        // 每分鐘一行的例行紀錄用 Debug 等級：正式站預設只記 Information 以上，
                        // 不然 pm2 的 log 一年會累積幾十萬行。要追查時把這個類別的 LogLevel 調成 Debug 即可。
                        // 啟動、停止與錯誤仍用 Information / Error，照常寫進 log。
                        _logger.LogDebug("已檢查過期預約");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "檢查過期預約時發生錯誤");
                }

                // 等待1分鐘
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }

            _logger.LogInformation("過期預約檢查服務已停止");
        }
    }
}

