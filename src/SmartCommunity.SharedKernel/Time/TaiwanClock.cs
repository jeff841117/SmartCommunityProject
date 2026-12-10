namespace SmartCommunity.SharedKernel.Time
{
    // TaiwanClock：全站唯一的「現在幾點（台灣時間）」來源。
    //
    // 為什麼需要：
    // 以前有兩套台灣時間工具（RepositorySqlHelper.GetTaiwanTime、ReservationService.GetTaiwanTime），
    // 還有不少地方直接用 DateTime.Now（伺服器本機時間）。正式站主機在台灣所以結果一樣，
    // 但只要部署到 UTC 主機（例如雲端、Docker），各處時間就會差 8 小時、互相對不上。
    //
    // 做法：
    // - 時間來源用 .NET 內建的 TimeProvider，一律先取 UTC 再換算成台灣時間，跟主機時區無關。
    // - 透過 DI 注入（Program.cs 註冊為單例）。測試時可以傳入假的 TimeProvider，指定「現在」是幾點，
    //   不用真的等時間經過，就能測到期、逾時這類流程。
    // - 類別的建構子參數寫成 TaiwanClock? clock = null：沒傳時用 TaiwanClock.System（真實時間），
    //   這樣既有直接 new 出來的地方（例如測試）不用全部改。
    //
    // 之後若要改時區或加「今天」「本週」之類的便利方法，改這個檔案即可。
    public sealed class TaiwanClock
    {
        // 台灣時區。Windows 與 Linux（.NET 6 起支援 IANA 名稱）都認得 "Asia/Taipei"；
        // 萬一主機沒有時區資料（例如精簡版容器），退回固定 UTC+8（台灣沒有日光節約時間，所以結果相同）。
        private static readonly TimeZoneInfo TaiwanTimeZone = ResolveTaiwanTimeZone();

        private readonly TimeProvider _timeProvider;

        public TaiwanClock(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        // 使用真實系統時間的時鐘；沒有透過 DI 取得時鐘的地方用它。
        public static TaiwanClock System { get; } = new(TimeProvider.System);

        // 現在的台灣時間（DateTime.Kind 為 Unspecified，和資料庫 datetime 欄位存的值一致）。
        public DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(_timeProvider.GetUtcNow().UtcDateTime, TaiwanTimeZone);

        // 把 UTC 時間換成台灣時間（例如資料來源給的是 UTC 時）。
        public static DateTime FromUtc(DateTime utcTime) => TimeZoneInfo.ConvertTimeFromUtc(utcTime, TaiwanTimeZone);

        // 把 API 收到的時間統一成台灣時間（各模組的輸入驗證共用）：
        // - 結尾是 Z（UTC，Kind = Utc）→ 換成台灣時間；
        // - 帶 +08:00 這類位移 → System.Text.Json 會先換成主機時間（Kind = Local），再換回 UTC 後轉台灣時間，跟主機時區無關；
        // - 沒有時區（網頁的 datetime-local 或 date）→ 直接當成台灣時間。
        public static DateTime ToTaiwanTime(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => FromUtc(value),
            DateTimeKind.Local => FromUtc(value.ToUniversalTime()),
            _ => value
        };

        private static TimeZoneInfo ResolveTaiwanTimeZone()
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
            }
            catch (Exception)
            {
                // 任何原因讀不到時區資料（找不到、資料損壞、沒有權限）都退回固定 +8：
                // 這段在 static 初始化裡，若讓例外丟出去，整個 TaiwanClock 都不能用，全站時間都會出錯。
                return TimeZoneInfo.CreateCustomTimeZone("Taiwan+8", TimeSpan.FromHours(8), "台灣時間", "台灣時間");
            }
        }
    }
}
