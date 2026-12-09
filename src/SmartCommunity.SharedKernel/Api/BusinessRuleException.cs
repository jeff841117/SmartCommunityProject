namespace SmartCommunity.SharedKernel.Api
{
    // BusinessRuleException：違反業務規則時丟出的例外，訊息是寫給使用者看的中文。
    //
    // 為什麼需要專用型別：
    // 以前用 ArgumentException、InvalidOperationException 表示業務錯誤，並把訊息原文顯示給使用者。
    // 但 .NET 框架、SqlClient 也會丟這兩種例外，訊息是英文、可能含內部細節，混在一起就會外洩。
    // 只有這個型別（和它的子類別）的訊息會原樣顯示；其他例外一律換成通用訊息，細節只寫進 log。
    //
    // 使用方式：throw new BusinessRuleException("可使用時間需介於 1 到 1440 分鐘之間。");
    // 之後若要依錯誤種類回不同狀態碼（例如 404、409），可以新增子類別，再到 GlobalExceptionHandler 對應。
    public class BusinessRuleException : Exception
    {
        public BusinessRuleException(string message)
            : base(message)
        {
        }
    }
}
