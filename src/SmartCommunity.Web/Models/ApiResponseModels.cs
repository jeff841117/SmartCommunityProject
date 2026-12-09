namespace SmartCommunity.Web.Models
{
    // 網站專用的回應格式（登入狀態、可用性摘要、診斷頁）。通用格式在 SharedKernel/Api/ApiResponseModels.cs。

    // 給前端快速判斷目前登入狀態的資料。
    public class CurrentUserResponse
    {
        public bool IsLoggedIn { get; set; }
        public int? UserId { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

    // 給簡化版設備可用性檢查使用。
    public class AvailabilitySummaryResponse
    {
        public bool IsAvailable { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    // 測試 / 偵錯頁面用的資料格式檢查回應。
    public class ReservationDataFormatResponse
    {
        public int ActiveReservationsCount { get; set; }
        public int WaitingReservationsCount { get; set; }
        public int HistoryReservationsCount { get; set; }
        public object? SampleActive { get; set; }
        public object? SampleWaiting { get; set; }
        public object? SampleHistory { get; set; }
        public ReservationDataTypesInfo DataTypes { get; set; } = new();
    }

    public class ReservationDataTypesInfo
    {
        public string ActiveType { get; set; } = string.Empty;
        public string WaitingType { get; set; } = string.Empty;
        public string HistoryType { get; set; } = string.Empty;
    }
}
