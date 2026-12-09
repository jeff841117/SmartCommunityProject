using sql.Models;
using sql.Repositories;
using System.Threading.Channels;

namespace sql.Services
{
    // PasswordResetEmailQueue：忘記密碼的寄信工作佇列（整個網站共用一份）。
    //
    // 為什麼需要：
    // 寄信要呼叫 Python / SMTP，通常要好幾秒。如果在請求裡同步等寄完，
    // 「帳號存在」的回應會比「帳號不存在」慢很多，攻擊者量回應時間就能判斷 email 有沒有註冊。
    // 改成丟進佇列、立刻回應，兩種情況的回應時間就差不多。
    //
    // 之後若要擴充：其他寄信（例如預約通知）也可以沿用同樣做法，另開一個佇列或把請求型別泛化。
    public sealed class PasswordResetEmailQueue
    {
        // 有上限的佇列：短時間大量申請時，超過的直接丟棄（寫 log），避免記憶體無限成長。
        // 申請端本身已有限流（每個 IP 每分鐘 10 次），正常情況不會塞滿。
        private readonly Channel<PasswordResetEmailRequest> _channel =
            Channel.CreateBounded<PasswordResetEmailRequest>(new BoundedChannelOptions(500)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true
            });

        private readonly ILogger<PasswordResetEmailQueue> _logger;

        public PasswordResetEmailQueue(ILogger<PasswordResetEmailQueue> logger)
        {
            _logger = logger;
        }

        public void Enqueue(PasswordResetEmailRequest request)
        {
            if (!_channel.Writer.TryWrite(request))
            {
                // 不記錄驗證碼，只記帳號編號。這組驗證碼不作廢也沒關係：沒人收到，10 分鐘後自動過期。
                _logger.LogWarning("忘記密碼寄信佇列已滿，帳號 {UserId} 的驗證碼信未寄出", request.UserId);
            }
        }

        public IAsyncEnumerable<PasswordResetEmailRequest> ReadAllAsync(CancellationToken cancellationToken)
        {
            return _channel.Reader.ReadAllAsync(cancellationToken);
        }
    }

    // PasswordResetEmailWorker：在背景一封一封寄出佇列裡的驗證碼信。
    // 寄信失敗時把那組驗證碼作廢（和原本同步流程的行為一致），並寫 log 讓管理者知道。
    public sealed class PasswordResetEmailWorker : BackgroundService
    {
        private readonly PasswordResetEmailQueue _queue;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<PasswordResetEmailWorker> _logger;

        public PasswordResetEmailWorker(
            PasswordResetEmailQueue queue,
            IServiceScopeFactory scopeFactory,
            ILogger<PasswordResetEmailWorker> logger)
        {
            _queue = queue;
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var request in _queue.ReadAllAsync(stoppingToken))
            {
                try
                {
                    // 寄信橋接與帳號資料存取都是「每個請求一份」（Scoped），背景服務要自己開一個範圍來取用。
                    using var scope = _scopeFactory.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<PasswordResetEmailBridge>();
                    var result = bridge.SendResetCodeEmail(request);

                    if (!result.Success)
                    {
                        // 信沒寄出去：只作廢這封信裡的那一組驗證碼，避免留下一組沒人收到的有效驗證碼，
                        // 也不會誤傷使用者在這期間重新申請的新驗證碼。
                        var accounts = scope.ServiceProvider.GetRequiredService<AccountRepository>();
                        accounts.CancelPasswordResetCode(request.UserId, request.VerificationCode);
                        _logger.LogWarning("帳號 {UserId} 的驗證碼信寄送失敗，已作廢該驗證碼", request.UserId);
                    }
                }
                catch (Exception ex)
                {
                    // 單封信失敗不可以讓背景服務停下來，否則之後的申請全部寄不出去。
                    _logger.LogError(ex, "背景寄送帳號 {UserId} 的驗證碼信時發生錯誤", request.UserId);
                }
            }
        }
    }
}
