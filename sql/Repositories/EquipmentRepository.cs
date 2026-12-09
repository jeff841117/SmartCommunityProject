using Dapper;
using sql.Models;

namespace sql.Repositories
{
    // EquipmentRepository 專門處理設備資料表的讀寫。
    // 這樣 Controller 與 Service 就不需要直接寫 SQL。
    //
    // 這支是第一個改用 Dapper 的 Repository：
    // - Dapper 依「欄位名稱 = 屬性名稱」（不分大小寫）自動把查詢結果轉成 Equipment，
    //   不用再一個欄位一個欄位 reader.GetXxx。
    // - 參數直接傳物件（例如 equipment 或 new { Id = ... }），Dapper 只會帶 SQL 裡有用到的 @參數，
    //   而且一律參數化，不會有 SQL Injection。
    // - Dapper 遇到連線還沒開時會自己開、用完自己關，所以不用再手動 connection.Open()。
    // 之後若設備多了新欄位：在 Equipment 模型加屬性，並把欄位補進下面的 INSERT / UPDATE 即可。
    public class EquipmentRepository
    {
        private readonly DBmanager _dbManager;

        public EquipmentRepository(DBmanager dbManager)
        {
            _dbManager = dbManager;
        }

        public List<Equipment> GetAll()
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Query<Equipment>(RepositorySqlHelper.SelectEquipmentSql).ToList();
        }

        public Equipment? GetById(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            return RepositorySqlHelper.GetEquipmentById(connection, equipmentId);
        }

        public void Create(Equipment equipment)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                INSERT INTO Equipment (equipmentName, EquipmentCategory, MaxUsers, AvailableTime, OpenTime, CloseTime)
                VALUES (@equipmentName, @EquipmentCategory, @MaxUsers, @AvailableTime, @OpenTime, @CloseTime)",
                equipment);
        }

        public void Update(Equipment equipment)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute(@"
                UPDATE Equipment
                SET equipmentName = @equipmentName,
                    EquipmentCategory = @EquipmentCategory,
                    MaxUsers = @MaxUsers,
                    AvailableTime = @AvailableTime,
                    OpenTime = @OpenTime,
                    CloseTime = @CloseTime
                WHERE Id = @Id",
                equipment);
        }

        public void Delete(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Execute("DELETE FROM Equipment WHERE Id = @Id", new { Id = equipmentId });
        }

        public int GetCurrentUsers(byte equipmentId)
        {
            using var connection = _dbManager.CreateConnection();
            return RepositorySqlHelper.GetCurrentUsers(connection, equipmentId);
        }
    }
}
