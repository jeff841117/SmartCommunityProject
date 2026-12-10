using System.Globalization;
using System.Text;

namespace SmartCommunity.Billing
{
    // BillService：社區帳單的業務規則（第 4 階段模組四）。
    //
    // - 後台頁面、前台頁面與 API 都呼叫這裡，規則與中文訊息只有一套。
    // - 違反規則時丟 BusinessRuleException：API 會回 400 + 這段中文（見 GlobalExceptionHandler）。
    // - 新增、批次產生、標記已繳、刪除都記一筆管理者操作紀錄（編號見 BillAuditCodes）。
    // - 「逾期」不存在資料庫：未繳且今天（台灣時間）已超過繳費期限就是逾期，由這裡用 TaiwanClock 算。
    // - 住戶看得到哪些帳單：用 IHouseholdDirectory 查出「這個帳號屬於哪一戶」，同一戶的成員看到同一份。
    // - 不串金流：只由管理員標記已繳。
    //
    // 權限：管理功能由 Controller 的 [Authorize(Policy = Manager)] 擋下；這裡只檢查業務規則。
    public class BillService
    {
        // 單筆金額上限。社區帳單不會超過這個數字；資料庫欄位 DECIMAL(10,2) 本身可以到將近一億。
        public const decimal MaxAmount = 1_000_000m;

        private static readonly DateTime EarliestDate = new(2000, 1, 1);
        private static readonly DateTime LatestDate = new(2100, 12, 31);
        private static readonly string[] PeriodFormats = { "yyyy-MM", "yyyy-M", "yyyy/MM", "yyyy/M" };

        private readonly BillRepository _repository;
        private readonly IHouseholdDirectory _householdDirectory;
        private readonly AdminActionLogService _adminActionLogService;
        private readonly TaiwanClock _clock;

        static BillService()
        {
            BillAuditCodes.RegisterNames();
        }

        public BillService(
            BillRepository repository,
            IHouseholdDirectory householdDirectory,
            AdminActionLogService adminActionLogService,
            TaiwanClock? clock = null)
        {
            _repository = repository;
            _householdDirectory = householdDirectory;
            _adminActionLogService = adminActionLogService;
            _clock = clock ?? TaiwanClock.System;
        }

        private DateTime Today => _clock.Now.Date;

        // ── 後台 ──

        public PagedResult<BillItem> GetBills(BillFilter? filter)
        {
            filter = NormalizeFilter(filter);
            var result = _repository.GetBills(filter, Today);
            FillDetails(result.Items);
            return result;
        }

        public BillItem GetBill(int id)
        {
            var item = _repository.GetBill(id) ?? throw new BusinessRuleException("找不到這筆帳單，請重新整理頁面。");
            FillDetails(new List<BillItem> { item });
            return item;
        }

        // 新增帳單時可以選的戶別：啟用中的戶。
        public IReadOnlyList<HouseholdSummary> GetHouseholdOptions() => _householdDirectory.GetActiveHouseholds();

        public BillItem CreateBill(BillInput? input, CurrentUser actor)
        {
            input ??= new BillInput();
            if (input.HouseholdId is not { } householdId)
            {
                throw new BusinessRuleException("請選擇帳單的戶別。");
            }

            var household = _householdDirectory.GetActiveHouseholds().FirstOrDefault(h => h.Id == householdId)
                ?? throw new BusinessRuleException("這一戶不存在或已停用，請重新選擇戶別。");
            var period = ParsePeriod(input.Period);
            var billType = ValidateBillType(input.BillType);
            var amount = ValidateAmount(input.Amount);
            var dueDate = ValidateDueDate(input.DueDate);

            var id = _repository.Create(household.Id, period, billType, amount, dueDate, actor.UserId ?? 0, _clock.Now)
                ?? throw new BusinessRuleException($"{household.Label} {period} 的{BillTypes.GetText(billType)}已經有帳單了，不能重複新增。");

            _adminActionLogService.LogAction(actor.UserId ?? 0, BillAuditCodes.CreateBill, BillAuditCodes.TargetBill, id,
                $"新增 {household.Label} {period} {BillTypes.GetText(billType)} {BillAmount.Format(amount)}");
            return GetBill(id);
        }

        // 批次產生某個帳期所有啟用中戶別的管理費。已經有這一期管理費的戶會略過，所以重複執行也不會出現第二筆。
        public BillBatchResult CreateManagementFees(BillBatchInput? input, CurrentUser actor)
        {
            input ??= new BillBatchInput();
            var period = ParsePeriod(input.Period);
            var amount = ValidateAmount(input.Amount);
            var dueDate = ValidateDueDate(input.DueDate);

            var households = _householdDirectory.GetActiveHouseholds();
            if (households.Count == 0)
            {
                throw new BusinessRuleException("目前沒有啟用中的戶別，請先到「住戶管理」建立戶別。");
            }

            var created = _repository.CreateBatch(households.Select(h => h.Id).ToList(), period, BillTypes.ManagementFee, amount, dueDate, actor.UserId ?? 0, _clock.Now);
            var result = new BillBatchResult { Period = period, CreatedCount = created, SkippedCount = households.Count - created };

            _adminActionLogService.LogAction(actor.UserId ?? 0, BillAuditCodes.BatchCreateBills, BillAuditCodes.TargetBill, 0,
                $"批次產生 {period} 管理費（每戶 {BillAmount.Format(amount)}）：新增 {result.CreatedCount} 戶，略過 {result.SkippedCount} 戶");
            return result;
        }

        public BillItem MarkPaid(int id, BillPaymentInput? input, CurrentUser actor)
        {
            input ??= new BillPaymentInput();
            if (input.PaymentMethod is not { } method || !PaymentMethods.Names.ContainsKey(method))
            {
                throw new BusinessRuleException("請選擇繳費方式。");
            }

            // 繳費日期：留白代表今天；不能是未來，也不能早於 2000 年。
            var paidDate = input.PaidDate.HasValue ? TaiwanClock.ToTaiwanTime(input.PaidDate.Value).Date : Today;
            if (paidDate < EarliestDate)
            {
                throw new BusinessRuleException("繳費日期不正確，請重新選擇。");
            }

            if (paidDate > Today)
            {
                throw new BusinessRuleException("繳費日期不能晚於今天。");
            }

            if (!_repository.MarkPaid(id, method, paidDate, actor.UserId ?? 0, _clock.Now))
            {
                throw _repository.GetBill(id) is null
                    ? new BusinessRuleException("找不到這筆帳單，請重新整理頁面。")
                    : new BusinessRuleException("這筆帳單已經繳過了。");
            }

            var item = GetBill(id);
            _adminActionLogService.LogAction(actor.UserId ?? 0, BillAuditCodes.MarkPaid, BillAuditCodes.TargetBill, id,
                $"{item.HouseholdLabel} {item.Period} {item.BillTypeText} 已繳（{item.PaymentMethodText}，{paidDate:yyyy-MM-dd}）");
            return item;
        }

        // 刪除未繳的帳單（開錯帳單時更正用）。已繳的帳單是繳費紀錄，不能刪。
        public void DeleteBill(int id, CurrentUser actor)
        {
            var item = GetBill(id);
            if (!_repository.DeleteUnpaid(id))
            {
                throw _repository.GetBill(id) is null
                    ? new BusinessRuleException("找不到這筆帳單，請重新整理頁面。")
                    : new BusinessRuleException("已繳的帳單不能刪除。");
            }

            _adminActionLogService.LogAction(actor.UserId ?? 0, BillAuditCodes.DeleteBill, BillAuditCodes.TargetBill, id,
                $"刪除 {item.HouseholdLabel} {item.Period} {item.BillTypeText} {item.AmountText}");
        }

        // 匯出 CSV（依目前篩選條件）。加 UTF-8 BOM，Excel 開中文才不會亂碼。
        // 超過 BillRepository.ExportLimit 筆時直接請使用者縮小範圍，不默默只匯出一部分。
        public byte[] ExportCsv(BillFilter? filter)
        {
            filter = NormalizeFilter(filter);
            var result = _repository.GetBills(filter, Today, all: true);
            if (result.TotalCount > BillRepository.ExportLimit)
            {
                throw new BusinessRuleException($"符合條件的帳單有 {result.TotalCount} 筆，超過一次匯出的上限 {BillRepository.ExportLimit} 筆，請先選擇帳期再匯出。");
            }

            var items = result.Items;
            FillDetails(items);

            var csv = new StringBuilder();
            csv.AppendLine("編號,戶別,帳期,類型,金額,繳費期限,狀態,繳費方式,繳費日期");
            foreach (var item in items)
            {
                csv.AppendLine(string.Join(",",
                    Csv(item.Id.ToString(CultureInfo.InvariantCulture)),
                    Csv(item.HouseholdLabel),
                    Csv(item.Period),
                    Csv(item.BillTypeText),
                    Csv(item.Amount.ToString("0.##", CultureInfo.InvariantCulture)),
                    Csv(item.DueDate.ToString("yyyy-MM-dd")),
                    Csv(item.StatusText),
                    Csv(item.PaymentMethodText),
                    Csv(item.PaidDate?.ToString("yyyy-MM-dd"))));
            }

            return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv.ToString())];
        }

        // ── 前台 ──

        public MyBillsView GetMyBills(CurrentUser user, int page = 1, int pageSize = 12)
        {
            var household = user.UserId is { } userId ? _householdDirectory.GetHouseholdOfUser(userId) : null;
            if (household is null)
            {
                return new MyBillsView { HasHousehold = false };
            }

            page = Math.Max(1, page);
            pageSize = pageSize is >= 1 and <= 50 ? pageSize : 12;
            var bills = _repository.GetHouseholdBills(household.Id, page, pageSize);
            foreach (var item in bills.Items)
            {
                item.HouseholdLabel = household.Label;
                item.IsOverdue = IsOverdue(item);
            }

            var summary = _repository.GetUnpaidSummary(household.Id, Today);
            return new MyBillsView
            {
                HasHousehold = true,
                HouseholdLabel = household.Label,
                UnpaidCount = summary.UnpaidCount,
                OverdueCount = summary.OverdueCount,
                UnpaidTotal = summary.UnpaidTotal,
                Bills = bills
            };
        }

        // 側邊欄「我的帳單」旁的未繳筆數。沒有登入或沒有綁定戶別時是 0。
        public int GetUnpaidCount(CurrentUser user)
        {
            var household = user.UserId is { } userId ? _householdDirectory.GetHouseholdOfUser(userId) : null;
            return household is null ? 0 : _repository.GetUnpaidSummary(household.Id, Today).UnpaidCount;
        }

        // ── 驗證 ──

        // 帳期接受「2027-01」「2027-1」「2027/01」，一律存成「2027-01」。
        private static string ParsePeriod(string? value)
        {
            var text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                throw new BusinessRuleException("請填寫帳期，例如「2027-01」。");
            }

            if (!DateTime.TryParseExact(text, PeriodFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            {
                throw new BusinessRuleException("帳期格式不正確，請用「2027-01」這樣的年-月格式。");
            }

            if (month < EarliestDate || month > LatestDate)
            {
                throw new BusinessRuleException("帳期不正確，請重新選擇。");
            }

            return month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        private static int ValidateBillType(int? value)
        {
            if (value is not { } type)
            {
                throw new BusinessRuleException("請選擇帳單類型。");
            }

            return BillTypes.Names.ContainsKey(type) ? type : throw new BusinessRuleException("帳單類型不正確，請重新選擇。");
        }

        // 金額：必填、大於 0、最多兩位小數、不超過上限。
        private static decimal ValidateAmount(decimal? value)
        {
            if (value is not { } amount)
            {
                throw new BusinessRuleException("請填寫金額。");
            }

            if (amount <= 0)
            {
                throw new BusinessRuleException("金額必須大於 0。");
            }

            if (decimal.Round(amount, 2) != amount)
            {
                throw new BusinessRuleException("金額最多到小數點後兩位。");
            }

            if (amount > MaxAmount)
            {
                throw new BusinessRuleException($"金額不能超過 {MaxAmount:N0} 元。");
            }

            return amount;
        }

        private static DateTime ValidateDueDate(DateTime? value)
        {
            if (value is not { } dueDate)
            {
                throw new BusinessRuleException("請填寫繳費期限。");
            }

            var date = TaiwanClock.ToTaiwanTime(dueDate).Date;
            if (date < EarliestDate || date > LatestDate)
            {
                throw new BusinessRuleException("繳費期限不正確，請重新選擇。");
            }

            return date;
        }

        // ── 共用 ──

        private static BillFilter NormalizeFilter(BillFilter? filter)
        {
            filter ??= new BillFilter();
            filter.Page = Math.Max(1, filter.Page);
            filter.PageSize = filter.PageSize is >= 1 and <= 100 ? filter.PageSize : 20;

            // 網址參數打錯時當成「全部」，不讓整頁出錯。
            if (!string.IsNullOrWhiteSpace(filter.Period))
            {
                try
                {
                    filter.Period = ParsePeriod(filter.Period);
                }
                catch (BusinessRuleException)
                {
                    filter.Period = null;
                }
            }
            else
            {
                filter.Period = null;
            }

            if (filter.BillType.HasValue && !BillTypes.Names.ContainsKey(filter.BillType.Value))
            {
                filter.BillType = null;
            }

            if (filter.Status is not null && !BillDisplayStatuses.FilterNames.ContainsKey(filter.Status))
            {
                filter.Status = null;
            }

            return filter;
        }

        private bool IsOverdue(BillItem item) => item.Status == BillStatuses.Unpaid && item.DueDate.Date < Today;

        // 帳單模組不直接讀戶別資料表：一次把這一頁用到的戶別查出來，填入顯示名稱；順便算出是否逾期。
        private void FillDetails(List<BillItem> items)
        {
            if (items.Count == 0)
            {
                return;
            }

            var households = _householdDirectory.GetHouseholds(items.Select(i => i.HouseholdId).Distinct().ToList());
            foreach (var item in items)
            {
                item.HouseholdLabel = households.TryGetValue(item.HouseholdId, out var household) ? household.Label : $"戶別 #{item.HouseholdId}";
                item.IsOverdue = IsOverdue(item);
            }
        }

        // CSV 欄位：加雙引號並跳脫內部的雙引號；以 = + - @ 開頭的文字前面加 '，避免 Excel 當成公式執行。
        private static string Csv(string? value)
        {
            var text = value ?? string.Empty;
            if (text.Length > 0 && "=+-@\t\r".Contains(text[0]))
            {
                text = "'" + text;
            }

            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }
    }
}
