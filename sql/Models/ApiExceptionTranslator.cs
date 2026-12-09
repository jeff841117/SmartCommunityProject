namespace sql.Models
{
    // 這個類別專門把例外訊息翻成比較適合給前端或使用者看的文字。
    // 新手可以把它理解成「技術錯誤 -> 使用者語言」的轉接器。
    //
    // 安全原則：
    // - 只有「我們自己丟出的業務規則錯誤」（ArgumentException、InvalidOperationException，
    //   訊息是我們寫好的中文）才可以原文顯示給使用者。
    // - 資料庫錯誤（SqlException）、空值錯誤等系統例外，原文可能含資料表名稱、SQL 片段或路徑，
    //   一律換成通用訊息，細節只寫進 log。
    // - 呼叫端常寫成 ToUserMessage(ex, ex.Message)，等於想把原文當預設值；
    //   這裡會辨識這種寫法，系統例外時改回通用訊息，所以呼叫端不用逐一修改。
    // 之後若新增自訂的業務例外類別，加到 IsBusinessRuleException 即可。
    public static class ApiExceptionTranslator
    {
        private const string GenericMessage = "系統發生錯誤，請聯繫管理員";

        public static string ToUserMessage(Exception exception, string defaultMessage = GenericMessage)
        {
            // 業務規則錯誤：訊息是專案自己寫的，可以直接顯示。
            if (IsBusinessRuleException(exception))
            {
                return exception.Message;
            }

            if (exception.Message.Contains("連接") || exception.Message.Contains("connection", StringComparison.OrdinalIgnoreCase))
            {
                return "系統暫時無法處理您的請求，請稍後再試";
            }

            if (exception.Message.Contains("超時") || exception.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            {
                return "請求超時，請檢查網路連接";
            }

            // 呼叫端把例外原文當成預設值傳進來時，不可以照原文回傳。
            if (string.IsNullOrWhiteSpace(defaultMessage) || defaultMessage == exception.Message)
            {
                return GenericMessage;
            }

            return defaultMessage;
        }

        // 只認「型別剛好是」這兩種，不包含子類別：
        // ArgumentNullException、ObjectDisposedException 等子類別的訊息是框架英文原文，不適合給使用者看。
        private static bool IsBusinessRuleException(Exception exception)
        {
            var type = exception.GetType();
            return type == typeof(ArgumentException)
                || type == typeof(InvalidOperationException)
                // 等不到設備鎖（同一台設備同時操作太多）：訊息是「目前使用人數較多，請稍後再試。」
                || exception is sql.Repositories.EquipmentBusyException;
        }
    }
}
