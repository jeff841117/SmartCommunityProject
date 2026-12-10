using Dapper;

namespace SmartCommunity.Parcels
{
    // ParcelRepository：Parcels 資料表的讀寫。
    //
    // 狀態變更的做法和第 1 階段的預約一樣：把「目前必須是待領取」寫進 UPDATE 的 WHERE（Status = 1）。
    // 兩位管理員同時把同一件標記為已領取，只有一位會真的更新到資料，另一位拿到「影響 0 筆」，
    // 由 ParcelService 查出目前狀態，換成中文訊息。
    //
    // 戶別名稱不在這裡 JOIN Households：快遞模組只透過 IHouseholdDirectory 取得戶別資料（見 ParcelService）。
    public class ParcelRepository
    {
        // 匯出 CSV 一次最多幾筆（超過時 ParcelService 會請使用者縮小範圍，不會默默截斷）。
        public const int ExportLimit = 5000;

        private const string ItemColumns = @"
            p.Id, p.HouseholdId, p.Carrier, p.TrackingNumber, p.Description, p.ReceivedAt, p.Status,
            p.PickedUpBy, p.PickedUpAt, p.ReturnReason, p.ReturnedAt";

        private const string ItemSelect = "SELECT " + ItemColumns + " FROM Parcels p";

        private readonly DBmanager _dbManager;

        public ParcelRepository(DBmanager dbManager)
        {
            _dbManager = dbManager;
        }

        // 後台列表。all = true 時不分頁（匯出 CSV 用，最多 ExportLimit 筆；TotalCount 仍是符合條件的總數）。
        public PagedResult<ParcelItem> GetParcels(ParcelFilter filter, bool all = false)
        {
            var (whereClause, parameters) = BuildWhere(filter);

            using var connection = _dbManager.CreateConnection();
            connection.Open();
            var total = connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM Parcels p {whereClause}", parameters);

            // 待領取排前面（管理室最常看），同狀態依收件時間新到舊。
            const string order = "ORDER BY CASE WHEN p.Status = 1 THEN 0 ELSE 1 END, p.ReceivedAt DESC, p.Id DESC";
            List<ParcelItem> items;
            if (all)
            {
                parameters.Add("Max", ExportLimit);
                items = connection.Query<ParcelItem>($"SELECT TOP (@Max) {ItemColumns} FROM Parcels p {whereClause} {order}", parameters).ToList();
            }
            else
            {
                parameters.Add("Offset", (filter.Page - 1) * filter.PageSize);
                parameters.Add("PageSize", filter.PageSize);
                items = connection.Query<ParcelItem>($@"
                    {ItemSelect} {whereClause} {order}
                    OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", parameters).ToList();
            }

            return new PagedResult<ParcelItem> { Items = items, TotalCount = total, Page = filter.Page, PageSize = filter.PageSize };
        }

        public ParcelItem? GetParcel(int id)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QuerySingleOrDefault<ParcelItem>($"{ItemSelect} WHERE p.Id = @Id", new { Id = id });
        }

        // 某一戶的快遞：待領取在前，其餘依收件時間新到舊。
        public PagedResult<ParcelItem> GetHouseholdParcels(int householdId, int page, int pageSize)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            var parameters = new { HouseholdId = householdId, Offset = (page - 1) * pageSize, PageSize = pageSize };
            var total = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Parcels WHERE HouseholdId = @HouseholdId", parameters);
            var items = connection.Query<ParcelItem>($@"
                {ItemSelect}
                WHERE p.HouseholdId = @HouseholdId
                ORDER BY CASE WHEN p.Status = 1 THEN 0 ELSE 1 END, p.ReceivedAt DESC, p.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", parameters).ToList();
            return new PagedResult<ParcelItem> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
        }

        public int CountPending(int householdId)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM Parcels WHERE HouseholdId = @HouseholdId AND Status = @Pending",
                new { HouseholdId = householdId, Pending = ParcelStatuses.Pending });
        }

        public int Create(int householdId, string carrier, string? trackingNumber, string description, DateTime receivedAt, int createdBy, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.ExecuteScalar<int>(@"
                INSERT INTO Parcels(HouseholdId, Carrier, TrackingNumber, Description, ReceivedAt, Status, CreatedBy, CreatedAt)
                OUTPUT INSERTED.Id
                VALUES(@HouseholdId, @Carrier, @TrackingNumber, @Description, @ReceivedAt, @Pending, @CreatedBy, @Now)",
                new
                {
                    HouseholdId = householdId,
                    Carrier = carrier,
                    TrackingNumber = trackingNumber,
                    Description = description,
                    ReceivedAt = receivedAt,
                    Pending = ParcelStatuses.Pending,
                    CreatedBy = createdBy,
                    Now = now
                });
        }

        // 待領取 → 已領取。回傳 false 代表這件已經不是待領取（或不存在）。
        public bool MarkPickedUp(int id, string pickedUpBy, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE Parcels SET Status = @PickedUp, PickedUpBy = @PickedUpBy, PickedUpAt = @Now, UpdatedAt = @Now
                WHERE Id = @Id AND Status = @Pending",
                new { Id = id, PickedUpBy = pickedUpBy, Now = now, PickedUp = ParcelStatuses.PickedUp, Pending = ParcelStatuses.Pending }) == 1;
        }

        // 待領取 → 已退回。回傳 false 代表這件已經不是待領取（或不存在）。
        public bool MarkReturned(int id, string reason, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE Parcels SET Status = @Returned, ReturnReason = @Reason, ReturnedAt = @Now, UpdatedAt = @Now
                WHERE Id = @Id AND Status = @Pending",
                new { Id = id, Reason = reason, Now = now, Returned = ParcelStatuses.Returned, Pending = ParcelStatuses.Pending }) == 1;
        }

        private static (string WhereClause, DynamicParameters Parameters) BuildWhere(ParcelFilter filter)
        {
            var where = new List<string>();
            var parameters = new DynamicParameters();

            if (filter.HouseholdId.HasValue)
            {
                where.Add("p.HouseholdId = @HouseholdId");
                parameters.Add("HouseholdId", filter.HouseholdId.Value);
            }

            if (filter.Status.HasValue)
            {
                where.Add("p.Status = @Status");
                parameters.Add("Status", filter.Status.Value);
            }

            // 日期含起訖兩天：結束日用「隔天 0 點之前」比較。
            if (filter.ReceivedFrom.HasValue)
            {
                where.Add("p.ReceivedAt >= @ReceivedFrom");
                parameters.Add("ReceivedFrom", filter.ReceivedFrom.Value.Date);
            }

            if (filter.ReceivedTo.HasValue)
            {
                where.Add("p.ReceivedAt < @ReceivedToExclusive");
                parameters.Add("ReceivedToExclusive", filter.ReceivedTo.Value.Date.AddDays(1));
            }

            if (!string.IsNullOrWhiteSpace(filter.Keyword))
            {
                // LIKE 的萬用字元先跳脫，輸入 % 或 _ 時照字面比對。
                where.Add(@"(p.Carrier LIKE @Keyword ESCAPE '\' OR p.TrackingNumber LIKE @Keyword ESCAPE '\' OR p.Description LIKE @Keyword ESCAPE '\')");
                parameters.Add("Keyword", "%" + filter.Keyword.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[") + "%");
            }

            return (where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", where), parameters);
        }
    }
}
