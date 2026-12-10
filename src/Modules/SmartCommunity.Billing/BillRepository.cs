using Dapper;
using Microsoft.Data.SqlClient;
using System.Data;

namespace SmartCommunity.Billing
{
    // BillRepository：Bills 資料表的讀寫。
    //
    // 重複帳單的防護有兩層：
    // 1. 新增（單筆或批次）前，先用 sp_getapplock 鎖住「這個帳期 + 這個類型」，同一期同類型的新增一次只跑一個，
    //    兩位管理員同時批次產生時，後到的會等前一個做完，再發現「已經有了」而略過。
    // 2. 唯一索引 UX_Bills_Household_Period_Type 做最後把關；萬一還是撞到，單筆新增回傳 null，由 BillService 轉成中文訊息。
    //
    // 標記已繳、刪除都把「目前必須是未繳」寫進 WHERE（Status = 1），用影響筆數判斷是否成功。
    // 戶別名稱不在這裡 JOIN Households：帳單模組只透過 IHouseholdDirectory 取得戶別資料（見 BillService）。
    public class BillRepository
    {
        // 匯出 CSV 一次最多幾筆（超過時 BillService 會請使用者縮小範圍，不會默默截斷）。
        public const int ExportLimit = 5000;

        private const string ItemColumns = @"
            b.Id, b.HouseholdId, b.Period, b.BillType, b.Amount, b.DueDate, b.Status, b.PaymentMethod, b.PaidDate";

        private const string ItemSelect = "SELECT " + ItemColumns + " FROM Bills b";

        // 逾期 = 未繳且今天已超過繳費期限（繳費期限當天還不算逾期）。
        private const string OverdueCondition = "(b.Status = 1 AND b.DueDate < @Today)";

        private readonly DBmanager _dbManager;

        public BillRepository(DBmanager dbManager)
        {
            _dbManager = dbManager;
        }

        // 後台列表。all = true 時不分頁（匯出 CSV 用，最多 ExportLimit 筆；TotalCount 仍是符合條件的總數）。
        public PagedResult<BillItem> GetBills(BillFilter filter, DateTime today, bool all = false)
        {
            var (whereClause, parameters) = BuildWhere(filter, today);

            using var connection = _dbManager.CreateConnection();
            connection.Open();
            var total = connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM Bills b {whereClause}", parameters);

            // 新的帳期在前；同一期依戶別、類型排列。
            const string order = "ORDER BY b.Period DESC, b.HouseholdId, b.BillType, b.Id";
            List<BillItem> items;
            if (all)
            {
                parameters.Add("Max", ExportLimit);
                items = connection.Query<BillItem>($"SELECT TOP (@Max) {ItemColumns} FROM Bills b {whereClause} {order}", parameters).ToList();
            }
            else
            {
                parameters.Add("Offset", (filter.Page - 1) * filter.PageSize);
                parameters.Add("PageSize", filter.PageSize);
                items = connection.Query<BillItem>($@"
                    {ItemSelect} {whereClause} {order}
                    OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", parameters).ToList();
            }

            return new PagedResult<BillItem> { Items = items, TotalCount = total, Page = filter.Page, PageSize = filter.PageSize };
        }

        public BillItem? GetBill(int id)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QuerySingleOrDefault<BillItem>($"{ItemSelect} WHERE b.Id = @Id", new { Id = id });
        }

        // 某一戶的帳單：未繳在前（繳費期限早的先），已繳依帳期新到舊。
        public PagedResult<BillItem> GetHouseholdBills(int householdId, int page, int pageSize)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            var parameters = new { HouseholdId = householdId, Offset = (page - 1) * pageSize, PageSize = pageSize };
            var total = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Bills WHERE HouseholdId = @HouseholdId", parameters);
            var items = connection.Query<BillItem>($@"
                {ItemSelect}
                WHERE b.HouseholdId = @HouseholdId
                ORDER BY CASE WHEN b.Status = 1 THEN 0 ELSE 1 END,
                         CASE WHEN b.Status = 1 THEN b.DueDate END,
                         b.Period DESC, b.BillType, b.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", parameters).ToList();
            return new PagedResult<BillItem> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
        }

        public UnpaidSummary GetUnpaidSummary(int householdId, DateTime today)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.QuerySingle<UnpaidSummary>($@"
                SELECT COUNT(*) AS UnpaidCount,
                       ISNULL(SUM(CASE WHEN {OverdueCondition} THEN 1 ELSE 0 END), 0) AS OverdueCount,
                       ISNULL(SUM(b.Amount), 0) AS UnpaidTotal
                FROM Bills b
                WHERE b.HouseholdId = @HouseholdId AND b.Status = 1",
                new { HouseholdId = householdId, Today = today.Date });
        }

        // 單筆新增。同一戶、同一帳期、同一類型已經有帳單時回傳 null。
        public int? Create(int householdId, string period, int billType, decimal amount, DateTime dueDate, int createdBy, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            connection.Open();
            using var transaction = connection.BeginTransaction();
            LockPeriod(connection, transaction, period, billType);

            try
            {
                var id = connection.ExecuteScalar<int?>(@"
                    IF NOT EXISTS (SELECT 1 FROM Bills WHERE HouseholdId = @HouseholdId AND Period = @Period AND BillType = @BillType)
                        INSERT INTO Bills(HouseholdId, Period, BillType, Amount, DueDate, Status, CreatedBy, CreatedAt)
                        OUTPUT INSERTED.Id
                        VALUES(@HouseholdId, @Period, @BillType, @Amount, @DueDate, @Unpaid, @CreatedBy, @Now)",
                    new { HouseholdId = householdId, Period = PeriodParameter(period), BillType = billType, Amount = amount, DueDate = dueDate.Date, Unpaid = BillStatuses.Unpaid, CreatedBy = createdBy, Now = now },
                    transaction);
                transaction.Commit();
                return id;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                // 唯一索引擋下重複（理論上 applock 已經避免，這裡是最後防線）。
                transaction.Rollback();
                return null;
            }
        }

        // 批次新增同一帳期、同一類型、同一金額的帳單給多戶。已經有帳單的戶略過，回傳實際新增幾筆。
        public int CreateBatch(IReadOnlyCollection<int> householdIds, string period, int billType, decimal amount, DateTime dueDate, int createdBy, DateTime now)
        {
            if (householdIds.Count == 0)
            {
                return 0;
            }

            using var connection = _dbManager.CreateConnection();
            connection.Open();
            using var transaction = connection.BeginTransaction();
            LockPeriod(connection, transaction, period, billType);

            // Dapper 傳入一串參數時，會對每一戶各執行一次，回傳的是全部影響筆數的總和。
            var created = connection.Execute(@"
                INSERT INTO Bills(HouseholdId, Period, BillType, Amount, DueDate, Status, CreatedBy, CreatedAt)
                SELECT @HouseholdId, @Period, @BillType, @Amount, @DueDate, @Unpaid, @CreatedBy, @Now
                WHERE NOT EXISTS (SELECT 1 FROM Bills WHERE HouseholdId = @HouseholdId AND Period = @Period AND BillType = @BillType)",
                householdIds.Select(id => new { HouseholdId = id, Period = PeriodParameter(period), BillType = billType, Amount = amount, DueDate = dueDate.Date, Unpaid = BillStatuses.Unpaid, CreatedBy = createdBy, Now = now }),
                transaction);
            transaction.Commit();
            return created;
        }

        // 未繳 → 已繳。回傳 false 代表這筆已經繳過（或不存在）。
        public bool MarkPaid(int id, int paymentMethod, DateTime paidDate, int recordedBy, DateTime now)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute(@"
                UPDATE Bills SET Status = @Paid, PaymentMethod = @PaymentMethod, PaidDate = @PaidDate, PaidRecordedBy = @RecordedBy, UpdatedAt = @Now
                WHERE Id = @Id AND Status = @Unpaid",
                new { Id = id, PaymentMethod = paymentMethod, PaidDate = paidDate.Date, RecordedBy = recordedBy, Now = now, Paid = BillStatuses.Paid, Unpaid = BillStatuses.Unpaid }) == 1;
        }

        // 刪除未繳的帳單（開錯帳單時更正用）。已繳的帳單不能刪，回傳 false。
        public bool DeleteUnpaid(int id)
        {
            using var connection = _dbManager.CreateConnection();
            return connection.Execute("DELETE FROM Bills WHERE Id = @Id AND Status = @Unpaid", new { Id = id, Unpaid = BillStatuses.Unpaid }) == 1;
        }

        // 同一個帳期 + 類型的新增一次只跑一個（鎖跟著交易，Commit 或 Rollback 時自動放開）。
        // sp_getapplock 拿不到鎖時（等超過 15 秒、或被選為死結犧牲者）不會丟例外，只會回傳負數，
        // 所以要讀回傳值：小於 0 就停下來回中文訊息，不在沒有鎖的情況下繼續寫入。
        private static void LockPeriod(IDbConnection connection, IDbTransaction transaction, string period, int billType)
        {
            var parameters = new DynamicParameters();
            parameters.Add("Resource", $"Bills:{period}:{billType}");
            parameters.Add("LockMode", "Exclusive");
            parameters.Add("LockOwner", "Transaction");
            parameters.Add("LockTimeout", 15000);
            parameters.Add("Result", dbType: DbType.Int32, direction: ParameterDirection.ReturnValue);
            connection.Execute("sp_getapplock", parameters, transaction, commandType: CommandType.StoredProcedure);

            if (parameters.Get<int>("Result") < 0)
            {
                throw new BusinessRuleException("其他管理員正在新增同一期的帳單，請稍後再試一次。");
            }
        }

        // 帳期欄位是 CHAR(7)：參數也用同樣的型別送出，資料庫不用先轉型，才能直接用到索引。
        // （Dapper 預設把 string 送成 nvarchar(4000)，比較時會把 CHAR 欄位轉型，可能變成整張表掃描。）
        private static DbString PeriodParameter(string period) =>
            new() { Value = period, IsAnsi = true, IsFixedLength = true, Length = 7 };

        private static (string WhereClause, DynamicParameters Parameters) BuildWhere(BillFilter filter, DateTime today)
        {
            var where = new List<string>();
            var parameters = new DynamicParameters();
            parameters.Add("Today", today.Date);

            if (!string.IsNullOrEmpty(filter.Period))
            {
                where.Add("b.Period = @Period");
                parameters.Add("Period", PeriodParameter(filter.Period));
            }

            if (filter.BillType.HasValue)
            {
                where.Add("b.BillType = @BillType");
                parameters.Add("BillType", filter.BillType.Value);
            }

            if (filter.HouseholdId.HasValue)
            {
                where.Add("b.HouseholdId = @HouseholdId");
                parameters.Add("HouseholdId", filter.HouseholdId.Value);
            }

            switch (filter.Status)
            {
                case BillDisplayStatuses.Unpaid:
                    where.Add("b.Status = 1");
                    break;
                case BillDisplayStatuses.Overdue:
                    where.Add(OverdueCondition);
                    break;
                case BillDisplayStatuses.Paid:
                    where.Add("b.Status = 2");
                    break;
            }

            return (where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", where), parameters);
        }
    }
}
