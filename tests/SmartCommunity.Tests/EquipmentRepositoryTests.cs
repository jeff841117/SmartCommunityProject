using Microsoft.Data.SqlClient;
using SmartCommunity.Web.Models;

namespace SmartCommunity.Tests
{
    // 設備資料表的讀寫測試。
    // 用途：Repository 改用 Dapper 時，確認每個欄位都還是讀寫得正確（型別是 tinyint / smallint / time，最容易對錯）。
    // 之後若設備多了新欄位，在 NewEquipment 補上欄位，並在 AssertSame 補一行比對即可。
    [Collection("Database")]
    public class EquipmentRepositoryTests
    {
        private const string NamePrefix = "設備讀寫測試";

        private static EquipmentRepository CreateRepository() =>
            new(new DBmanager(TestDatabase.ConnectionString));

        private static Equipment NewEquipment(string suffix) => new()
        {
            equipmentName = $"{NamePrefix}{suffix}",
            EquipmentCategory = "器材",
            MaxUsers = 7,
            AvailableTime = 90,
            OpenTime = new TimeSpan(6, 30, 0),
            CloseTime = new TimeSpan(22, 15, 0)
        };

        private static void CleanUp()
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("DELETE FROM Equipment WHERE equipmentName LIKE @Prefix", connection);
            command.Parameters.AddWithValue("@Prefix", NamePrefix + "%");
            command.ExecuteNonQuery();
            TestDatabase.ReseedEquipmentIdentity(connection);
        }

        private static void AssertSame(Equipment expected, Equipment? actual)
        {
            Assert.NotNull(actual);
            Assert.Equal(expected.equipmentName, actual!.equipmentName);
            Assert.Equal(expected.EquipmentCategory, actual.EquipmentCategory);
            Assert.Equal(expected.MaxUsers, actual.MaxUsers);
            Assert.Equal(expected.AvailableTime, actual.AvailableTime);
            Assert.Equal(expected.OpenTime, actual.OpenTime);
            Assert.Equal(expected.CloseTime, actual.CloseTime);
        }

        [Fact]
        public void 新增修改刪除設備_每個欄位都讀寫正確()
        {
            CleanUp();
            var repository = CreateRepository();
            var created = NewEquipment(Guid.NewGuid().ToString("N")[..8]);

            repository.Create(created);

            // GetAll 要找得到剛新增的設備，而且欄位完全一致。
            var fromList = repository.GetAll().Single(e => e.equipmentName == created.equipmentName);
            Assert.True(fromList.Id > 0);
            AssertSame(created, fromList);

            // GetById 與共用 helper 版（排隊 Repository 經由 helper 讀設備）讀到的要一樣。
            AssertSame(created, repository.GetById(fromList.Id));
            AssertSame(created, TestDatabase.CreateRepositories().Queues.GetEquipmentById(fromList.Id));

            // 修改每個欄位後再讀回來。
            var updated = new Equipment
            {
                Id = fromList.Id,
                equipmentName = created.equipmentName + "改",
                EquipmentCategory = "場館",
                MaxUsers = 3,
                AvailableTime = 45,
                OpenTime = new TimeSpan(8, 0, 0),
                CloseTime = new TimeSpan(20, 45, 30)
            };
            repository.Update(updated);
            AssertSame(updated, repository.GetById(fromList.Id));

            // 新設備沒有使用中的預約。
            Assert.Equal(0, repository.GetCurrentUsers(fromList.Id));

            repository.Delete(fromList.Id);
            Assert.Null(repository.GetById(fromList.Id));
        }

        [Fact]
        public void 查詢不存在的設備_回傳null()
        {
            var repository = CreateRepository();
            // 從 255 往下找一個資料表裡沒有用到的編號，不去刪任何現有資料。
            var usedIds = repository.GetAll().Select(e => e.Id).ToHashSet();
            var missingId = Enumerable.Range(1, 255).Select(i => (byte)(256 - i)).First(id => !usedIds.Contains(id));

            Assert.Null(repository.GetById(missingId));
        }
    }
}
