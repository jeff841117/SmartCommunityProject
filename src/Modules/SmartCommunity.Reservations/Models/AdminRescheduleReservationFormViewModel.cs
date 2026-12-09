using System.ComponentModel.DataAnnotations;

namespace SmartCommunity.Reservations
{
    // 管理者改期未來預約的請求（後台表單與 /api/admin/... 共用，也直接傳給 ReservationService）。
    // 因為服務層會用到，所以放在預約模組；類別名稱維持不變，Swagger 的 schema 名稱也不變。
    public class AdminRescheduleReservationFormViewModel
    {
        [Required(ErrorMessage = "請提供預約編號")]
        public int ReservationId { get; set; }

        [Required(ErrorMessage = "請選擇新的預約日期")]
        public string ReservationDate { get; set; } = string.Empty;

        [Required(ErrorMessage = "請選擇新的預約時間")]
        public string SelectedSlotStartTime { get; set; } = string.Empty;

        public bool ConfirmQueueExpected { get; set; }
    }
}
