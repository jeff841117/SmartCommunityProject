using System.Text;

namespace SmartCommunity.Parcels
{
    // ParcelService：快遞代收的業務規則（第 4 階段模組三）。
    //
    // - 後台頁面、前台頁面與 API 都呼叫這裡，規則與中文訊息只有一套。
    // - 違反規則時丟 BusinessRuleException：API 會回 400 + 這段中文（見 GlobalExceptionHandler）。
    // - 管理員的登記、標記已領取、標記退回都記一筆管理者操作紀錄（編號見 ParcelAuditCodes）。
    // - 住戶看得到哪些快遞：用 IHouseholdDirectory 查出「這個帳號屬於哪一戶」，同一戶的成員看到的是同一份清單。
    //   不把戶別存在登入資料裡，因為管理員可能隨時調整住戶的戶別。
    //
    // 權限：管理功能由 Controller 的 [Authorize(Policy = Manager)] 擋下；這裡只檢查業務規則。
    public class ParcelService
    {
        public const int CarrierMaxLength = 30;
        public const int TrackingNumberMaxLength = 50;
        public const int DescriptionMaxLength = 100;
        public const int PickedUpByMaxLength = 30;
        public const int ReturnReasonMaxLength = 200;

        // 合理的日期範圍：收件時間與篩選日期都不能早於 2000 年；篩選日期也不能晚於 2100 年
        // （太極端的日期會讓日期運算或 SQL 的 datetime 出錯，變成 500 而不是中文訊息）。
        private static readonly DateTime EarliestTime = new(2000, 1, 1);
        private static readonly DateTime LatestFilterDate = new(2100, 12, 31);

        private readonly ParcelRepository _repository;
        private readonly IHouseholdDirectory _householdDirectory;
        private readonly AdminActionLogService _adminActionLogService;
        private readonly TaiwanClock _clock;

        static ParcelService()
        {
            ParcelAuditCodes.RegisterNames();
        }

        public ParcelService(
            ParcelRepository repository,
            IHouseholdDirectory householdDirectory,
            AdminActionLogService adminActionLogService,
            TaiwanClock? clock = null)
        {
            _repository = repository;
            _householdDirectory = householdDirectory;
            _adminActionLogService = adminActionLogService;
            _clock = clock ?? TaiwanClock.System;
        }

        // ── 後台 ──

        public PagedResult<ParcelItem> GetParcels(ParcelFilter? filter)
        {
            filter = NormalizeFilter(filter);
            var result = _repository.GetParcels(filter);
            FillHouseholdLabels(result.Items);
            return result;
        }

        public ParcelItem GetParcel(int id)
        {
            var item = _repository.GetParcel(id) ?? throw new BusinessRuleException("找不到這件快遞，請重新整理頁面。");
            FillHouseholdLabels(new List<ParcelItem> { item });
            return item;
        }

        // 登記代收時可以選的戶別：啟用中的戶。
        public IReadOnlyList<HouseholdSummary> GetHouseholdOptions() => _householdDirectory.GetActiveHouseholds();

        public ParcelItem RegisterParcel(ParcelInput? input, CurrentUser actor)
        {
            input ??= new ParcelInput();
            var now = _clock.Now;

            if (input.HouseholdId is not { } householdId)
            {
                throw new BusinessRuleException("請選擇收件的戶別。");
            }

            var household = _householdDirectory.GetActiveHouseholds().FirstOrDefault(h => h.Id == householdId)
                ?? throw new BusinessRuleException("這一戶不存在或已停用，請重新選擇戶別。");

            var carrier = Required(input.Carrier, "請填寫物流業者。", CarrierMaxLength, $"物流業者最多 {CarrierMaxLength} 個字。");
            var description = Required(input.Description, "請填寫品項描述，例如「紙箱一件」。", DescriptionMaxLength, $"品項描述最多 {DescriptionMaxLength} 個字。");
            var trackingNumber = string.IsNullOrWhiteSpace(input.TrackingNumber) ? null : input.TrackingNumber.Trim();
            if (trackingNumber is { Length: > TrackingNumberMaxLength })
            {
                throw new BusinessRuleException($"追蹤號碼最多 {TrackingNumberMaxLength} 個字。");
            }

            // 收件時間：空白代表現在；只取到分鐘。不能是未來（容許 5 分鐘誤差，避免電腦時鐘稍快就被擋）。
            var receivedAt = TrimToMinute(input.ReceivedAt.HasValue ? TaiwanClock.ToTaiwanTime(input.ReceivedAt.Value) : now);
            if (receivedAt < EarliestTime)
            {
                throw new BusinessRuleException("收件時間不正確，請重新選擇。");
            }

            if (receivedAt > now.AddMinutes(5))
            {
                throw new BusinessRuleException("收件時間不能晚於現在。");
            }

            // 容許範圍內的「未來」時間一律存成現在：避免出現「領取時間早於收件時間」的紀錄。
            var nowMinute = TrimToMinute(now);
            if (receivedAt > nowMinute)
            {
                receivedAt = nowMinute;
            }

            var id = _repository.Create(household.Id, carrier, trackingNumber, description, receivedAt, actor.UserId ?? 0, now);
            _adminActionLogService.LogAction(actor.UserId ?? 0, ParcelAuditCodes.RegisterParcel, ParcelAuditCodes.TargetParcel, id,
                $"登記 {household.Label} 的快遞：{carrier} {Shorten(description)}");
            return GetParcel(id);
        }

        public ParcelItem MarkPickedUp(int id, ParcelPickupInput? input, CurrentUser actor)
        {
            var pickedUpBy = Required(input?.PickedUpBy, "請填寫領取人，例如「本人」或代領人的名字。", PickedUpByMaxLength, $"領取人最多 {PickedUpByMaxLength} 個字。");
            if (!_repository.MarkPickedUp(id, pickedUpBy, _clock.Now))
            {
                throw TransitionRejected(id, alreadyPickedUp: "這件快遞已經領取了。", alreadyReturned: "這件快遞已經退回，不能再標記為已領取。");
            }

            var item = GetParcel(id);
            _adminActionLogService.LogAction(actor.UserId ?? 0, ParcelAuditCodes.MarkPickedUp, ParcelAuditCodes.TargetParcel, id,
                $"{item.HouseholdLabel} 的快遞已領取（領取人：{pickedUpBy}）");
            return item;
        }

        public ParcelItem MarkReturned(int id, ParcelReturnInput? input, CurrentUser actor)
        {
            var reason = Required(input?.Reason, "請填寫退回原因。", ReturnReasonMaxLength, $"退回原因最多 {ReturnReasonMaxLength} 個字。");
            if (!_repository.MarkReturned(id, reason, _clock.Now))
            {
                throw TransitionRejected(id, alreadyPickedUp: "這件快遞已經領取，不能再改成退回。", alreadyReturned: "這件快遞已經退回了。");
            }

            var item = GetParcel(id);
            _adminActionLogService.LogAction(actor.UserId ?? 0, ParcelAuditCodes.MarkReturned, ParcelAuditCodes.TargetParcel, id,
                $"{item.HouseholdLabel} 的快遞已退回：{Shorten(reason)}");
            return item;
        }

        // 匯出 CSV（依目前篩選條件）。加 UTF-8 BOM，Excel 開中文才不會亂碼。
        // 超過 ParcelRepository.ExportLimit 筆時直接請使用者縮小範圍，不默默只匯出一部分。
        public byte[] ExportCsv(ParcelFilter? filter)
        {
            filter = NormalizeFilter(filter);
            var result = _repository.GetParcels(filter, all: true);
            if (result.TotalCount > ParcelRepository.ExportLimit)
            {
                throw new BusinessRuleException($"符合條件的快遞有 {result.TotalCount} 件，超過一次匯出的上限 {ParcelRepository.ExportLimit} 件，請縮小日期範圍後再匯出。");
            }

            var items = result.Items;
            FillHouseholdLabels(items);

            var csv = new StringBuilder();
            csv.AppendLine("編號,戶別,物流業者,追蹤號碼,品項,收件時間,狀態,領取人,領取時間,退回原因,退回時間");
            foreach (var item in items)
            {
                csv.AppendLine(string.Join(",",
                    Csv(item.Id.ToString()),
                    Csv(item.HouseholdLabel),
                    Csv(item.Carrier),
                    Csv(item.TrackingNumber),
                    Csv(item.Description),
                    Csv(item.ReceivedAt.ToString("yyyy-MM-dd HH:mm")),
                    Csv(item.StatusText),
                    Csv(item.PickedUpBy),
                    Csv(item.PickedUpAt?.ToString("yyyy-MM-dd HH:mm")),
                    Csv(item.ReturnReason),
                    Csv(item.ReturnedAt?.ToString("yyyy-MM-dd HH:mm"))));
            }

            return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv.ToString())];
        }

        // ── 前台 ──

        public MyParcelsView GetMyParcels(CurrentUser user, int page = 1, int pageSize = 10)
        {
            var household = user.UserId is { } userId ? _householdDirectory.GetHouseholdOfUser(userId) : null;
            if (household is null)
            {
                return new MyParcelsView { HasHousehold = false };
            }

            page = Math.Max(1, page);
            pageSize = pageSize is >= 1 and <= 50 ? pageSize : 10;
            var parcels = _repository.GetHouseholdParcels(household.Id, page, pageSize);
            parcels.Items.ForEach(item => item.HouseholdLabel = household.Label);

            return new MyParcelsView
            {
                HasHousehold = true,
                HouseholdLabel = household.Label,
                PendingCount = _repository.CountPending(household.Id),
                Parcels = parcels
            };
        }

        // 側邊欄與首頁的「待領取 N 件」。沒有登入或沒有綁定戶別時是 0。
        public int GetPendingCount(CurrentUser user)
        {
            var household = user.UserId is { } userId ? _householdDirectory.GetHouseholdOfUser(userId) : null;
            return household is null ? 0 : _repository.CountPending(household.Id);
        }

        // ── 共用 ──

        private static ParcelFilter NormalizeFilter(ParcelFilter? filter)
        {
            filter ??= new ParcelFilter();
            filter.Page = Math.Max(1, filter.Page);
            filter.PageSize = filter.PageSize is >= 1 and <= 100 ? filter.PageSize : 20;
            if (filter.Status.HasValue && !ParcelStatuses.Names.ContainsKey(filter.Status.Value))
            {
                filter.Status = null;   // 不認得的狀態當成「全部」，不讓網址參數打錯就整頁出錯
            }

            // 太極端的日期（例如 0001-01-01、9999-12-31）當成沒填，理由同上。
            if (filter.ReceivedFrom is { } from && (from < EarliestTime || from > LatestFilterDate))
            {
                filter.ReceivedFrom = null;
            }

            if (filter.ReceivedTo is { } to && (to < EarliestTime || to > LatestFilterDate))
            {
                filter.ReceivedTo = null;
            }

            return filter;
        }

        // 快遞模組不直接讀戶別資料表：一次把這一頁用到的戶別查出來，填入顯示名稱。
        private void FillHouseholdLabels(List<ParcelItem> items)
        {
            if (items.Count == 0)
            {
                return;
            }

            var households = _householdDirectory.GetHouseholds(items.Select(i => i.HouseholdId).Distinct().ToList());
            foreach (var item in items)
            {
                item.HouseholdLabel = households.TryGetValue(item.HouseholdId, out var household) ? household.Label : $"戶別 #{item.HouseholdId}";
            }
        }

        // 狀態更新影響 0 筆：查出目前狀態，給對應的中文訊息。
        private BusinessRuleException TransitionRejected(int id, string alreadyPickedUp, string alreadyReturned)
        {
            var current = _repository.GetParcel(id);
            return current?.Status switch
            {
                null => new BusinessRuleException("找不到這件快遞，請重新整理頁面。"),
                ParcelStatuses.PickedUp => new BusinessRuleException(alreadyPickedUp),
                ParcelStatuses.Returned => new BusinessRuleException(alreadyReturned),
                _ => new BusinessRuleException("資料剛被其他管理員修改，請重新整理頁面後再試一次。")
            };
        }

        private static string Required(string? value, string emptyMessage, int maxLength, string tooLongMessage)
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                throw new BusinessRuleException(emptyMessage);
            }

            if (trimmed.Length > maxLength)
            {
                throw new BusinessRuleException(tooLongMessage);
            }

            return trimmed;
        }

        // CSV 欄位：加雙引號並跳脫內部的雙引號。
        // 以 = + - @ 開頭的文字前面加 '，避免 Excel 把它當成公式執行（CSV 公式注入）。
        private static string Csv(string? value)
        {
            var text = value ?? string.Empty;
            if (text.Length > 0 && "=+-@\t\r".Contains(text[0]))
            {
                text = "'" + text;
            }

            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        private static DateTime TrimToMinute(DateTime value) =>
            new(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, DateTimeKind.Unspecified);

        // 操作紀錄的原因欄位最多 255 字：自由文字太長時截斷，避免整筆紀錄寫不進去。
        private static string Shorten(string text) => text.Length <= 60 ? text : text[..60] + "…";
    }
}
