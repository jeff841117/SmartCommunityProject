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
            var queue = new List<WaitingQueue>();

            using var cmd = new SqlCommand(
                "SELECT * FROM WaitingQueue WHERE EquipmentId = @EquipmentId ORDER BY QueueTime",
                connection);
            cmd.Parameters.AddWithValue("@EquipmentId", equipmentId);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                queue.Add(new WaitingQueue
                {
                    Id = reader.GetInt32(reader.GetOrdinal("Id")),
                    EquipmentId = reader.GetByte(reader.GetOrdinal("EquipmentId")),
                    UserId = reader.GetString(reader.GetOrdinal("UserId")),
                    QueueTime = reader.GetDateTime(reader.GetOrdinal("QueueTime")),
                    Position = reader.GetInt32(reader.GetOrdinal("Position"))
                });
            }

            return queue;
        }

        public static void InsertReservation(SqlConnection connection, Reservation reservation)
        {
            using var cmd = new SqlCommand(
                "INSERT INTO Reservations (EquipmentId, UserId, StartTime, ReservationTime, Status) VALUES (@EquipmentId, @UserId, @StartTime, @ReservationTime, @Status)",
                connection);
            cmd.Parameters.AddWithValue("@EquipmentId", reservation.EquipmentId);
            cmd.Parameters.AddWithValue("@UserId", reservation.UserId);
            cmd.Parameters.AddWithValue("@StartTime", reservation.StartTime);
            cmd.Parameters.AddWithValue("@ReservationTime", reservation.ReservationTime);
            cmd.Parameters.AddWithValue("@Status", (int)reservation.Status);
            cmd.ExecuteNonQuery();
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
