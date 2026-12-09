using Dapper;
using Microsoft.Data.SqlClient;
using sql.Models;

namespace sql.Repositories
{
    // 這個 helper 用來集中 repository 之間會重複使用的小型查詢與映射。
    // 好處是：
    // 1. 避免每個 repository 都複製一份很像的 SQL
    // 2. 後面若欄位調整，只要集中改少數地方
    internal static class RepositorySqlHelper
    {
        // 讀設備用的 SQL。故意用 SELECT *：舊資料表若還沒有 EquipmentCategory 欄位，
        // Dapper 找不到對應欄位就不會覆寫，Equipment 會保留預設值「場館」，前台篩選不會因此失敗。
        public const string SelectEquipmentSql = "SELECT * FROM Equipment";

        // connection 可以是已開啟（其他 Repository 在同一條連線裡接著查）或未開啟（Dapper 會自己開關）。
        public static Equipment? GetEquipmentById(SqlConnection connection, byte equipmentId)
        {
            return connection.QuerySingleOrDefault<Equipment>(
                SelectEquipmentSql + " WHERE Id = @Id",
                new { Id = equipmentId });
        }

        public static int GetCurrentUsers(SqlConnection connection, byte equipmentId)
        {
            return connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM Reservations WHERE EquipmentId = @EquipmentId AND Status = @Status",
                new { EquipmentId = equipmentId, Status = (int)ReservationStatus.InProgress });
        }

        // 這一輪把等待中的名單也收進 helper，
        // 讓像 notifier 這種非 repository 元件也能安全重用同一套查詢。
        public static List<WaitingQueue> GetWaitingQueue(SqlConnection connection, byte equipmentId)
        {
            // 只取畫面通知需要的 5 個欄位，和改寫前一致（ReservationId / QueueType / QueueStatus 不填）。
            return connection.Query<WaitingQueue>(
                "SELECT Id, EquipmentId, UserId, QueueTime, Position FROM WaitingQueue WHERE EquipmentId = @EquipmentId ORDER BY QueueTime",
                new { EquipmentId = equipmentId }).ToList();
        }

        public static void InsertReservation(SqlConnection connection, Reservation reservation)
        {
            connection.Execute(
                "INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status) VALUES (@EquipmentId, @UserId, @StartTime, @ReservationTime, @Status)",
                new
                {
                    reservation.EquipmentId,
                    reservation.UserId,
                    reservation.StartTime,
                    reservation.ReservationTime,
                    Status = (int)reservation.Status // 列舉明確轉成 int，和資料表欄位型別一致
                });
        }

        public static DateTime GetTaiwanTime()
        {
            try
            {
                var taiwanTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, taiwanTimeZone);
            }
            catch
            {
                return DateTime.UtcNow.AddHours(8);
            }
        }
    }
}
