namespace SmartCommunity.Web.Models
{
    public class EquipmentManagementPageViewModel
    {
        public List<Equipment> Equipments { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
        public AddEquipmentFormViewModel AddEquipmentForm { get; set; } = new();
    }

    public class EquipmentReservationPageViewModel
    {
        public List<Equipment> Equipments { get; set; } = new();
        public int SlotIntervalMinutes { get; set; }
        public int AdvanceReservationDays { get; set; }
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

    public class AccountManagementPageViewModel
    {
        public AccountManagementFilter Filter { get; set; } = new();
        public AccountManagementQueryResult QueryResult { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
        public AddAccountFormViewModel AddAccountForm { get; set; } = new();
    }

    public class ReservationManagementPageViewModel
    {
        public ReservationDashboardFilter Filter { get; set; } = new();
        public List<ReservationDashboardFilterOption> ScheduledStatusOptions { get; set; } = new();
        public List<ReservationDashboardFilterOption> WaitingQueueTypeOptions { get; set; } = new();
        public ReservationDashboardResponse Dashboard { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

    public class AdminActionLogPageViewModel
    {
        public AdminActionLogFilter Filter { get; set; } = new();
        public List<AdminActionFilterOption> ActionTypeOptions { get; set; } = new();
        public List<AdminActionFilterOption> TargetTypeOptions { get; set; } = new();
        public AdminActionLogQueryResult QueryResult { get; set; } = new();
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

    public class MyReservationsPageViewModel
    {
        public string CurrentUserName { get; set; } = string.Empty;
        public bool IsManager { get; set; }
    }

}
