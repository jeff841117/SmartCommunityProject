namespace SmartCommunity.SharedKernel.Api
{
    // 分頁查詢結果：列表頁與 API 共用（公告、快遞、帳單模組都用這個格式回傳）。
    // Page 從 1 開始；TotalPages 至少是 1，空清單時頁面仍顯示「第 1 / 1 頁」。
    public class PagedResult<T>
    {
        public List<T> Items { get; set; } = new();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }

        public int TotalPages => PageSize <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(TotalCount / (double)PageSize));
        public bool HasPreviousPage => Page > 1;
        public bool HasNextPage => Page < TotalPages;
    }
}
