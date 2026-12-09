namespace SmartCommunity.Announcements
{
    // AnnouncementService：公告的業務規則（第 4 階段模組二）。
    //
    // - 後台頁面、前台頁面與 API 都呼叫這裡，規則與中文訊息只有一套。
    // - 違反規則時丟 BusinessRuleException：API 會回 400 + 這段中文（見 GlobalExceptionHandler）。
    // - 管理員的新增、修改、下架都記一筆管理者操作紀錄（編號見 AnnouncementAuditCodes）。
    // - 住戶看得到哪些公告：用 IHouseholdDirectory 查出「這個帳號屬於哪一棟」，只列出全體公告與這一棟的公告。
    //   不把棟別存在登入資料裡，因為管理員可能隨時調整住戶的戶別。
    //
    // 權限：管理功能由 Controller 的 [Authorize(Policy = Manager)] 擋下；這裡只檢查業務規則。
    public class AnnouncementService
    {
        public const int TitleMaxLength = 100;
        public const int ContentMaxLength = 4000;

        // 資料庫 DATETIME 欄位能存的範圍內，再限制在合理年份，避免打錯年份（例如 0202 年）。
        private static readonly DateTime EarliestTime = new(2000, 1, 1);
        private static readonly DateTime LatestTime = new(2100, 1, 1);

        private readonly AnnouncementRepository _repository;
        private readonly IHouseholdDirectory _householdDirectory;
        private readonly AdminActionLogService _adminActionLogService;
        private readonly TaiwanClock _clock;

        static AnnouncementService()
        {
            AnnouncementAuditCodes.RegisterNames();
        }

        public AnnouncementService(
            AnnouncementRepository repository,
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

        public PagedResult<AnnouncementItem> GetAnnouncements(AnnouncementFilter? filter)
        {
            filter ??= new AnnouncementFilter();
            filter.Page = Math.Max(1, filter.Page);
            filter.PageSize = filter.PageSize is >= 1 and <= 100 ? filter.PageSize : 20;

            var now = _clock.Now;
            var result = _repository.GetAnnouncements(filter, now);
            result.Items.ForEach(item => item.Status = GetStatus(item, now));
            return result;
        }

        public AnnouncementItem GetAnnouncement(int id)
        {
            var item = _repository.GetAnnouncement(id) ?? throw new BusinessRuleException("找不到這則公告，請重新整理頁面。");
            item.Status = GetStatus(item, _clock.Now);
            return item;
        }

        // 可以選的發送棟別：目前有啟用中戶別的棟別。只能從這裡選，避免打錯字發出一則沒有人收得到的公告。
        public IReadOnlyList<string> GetTargetBuildings()
        {
            return _householdDirectory.GetActiveHouseholds()
                .Select(h => h.Building)
                .Distinct()
                .ToList();
        }

        public AnnouncementItem CreateAnnouncement(AnnouncementInput? input, CurrentUser actor)
        {
            var now = _clock.Now;
            var normalized = Normalize(input, now);
            var id = _repository.Create(normalized, actor.UserId ?? 0, now);

            _adminActionLogService.LogAction(actor.UserId ?? 0, AnnouncementAuditCodes.CreateAnnouncement, AnnouncementAuditCodes.TargetAnnouncement, id,
                $"新增公告「{Shorten(normalized.Title)}」（{AnnouncementCategories.GetText(normalized.Category)}，{AnnouncementAudience.Format(normalized.Buildings.ToList())}）");
            return GetAnnouncement(id);
        }

        public AnnouncementItem UpdateAnnouncement(int id, AnnouncementInput? input, CurrentUser actor)
        {
            var now = _clock.Now;
            // 原本就指定的棟別不再檢查：某棟暫時沒有啟用中的戶別時，只改錯字也不會被擋下。
            var existingBuildings = _repository.GetAnnouncement(id)?.Buildings ?? new List<string>();
            var normalized = Normalize(input, now, existingBuildings);
            if (!_repository.Update(id, normalized, now))
            {
                throw NotEditable(id, "這則公告已下架，不能再修改。");
            }

            _adminActionLogService.LogAction(actor.UserId ?? 0, AnnouncementAuditCodes.UpdateAnnouncement, AnnouncementAuditCodes.TargetAnnouncement, id,
                $"修改公告「{Shorten(normalized.Title)}」");
            return GetAnnouncement(id);
        }

        public void WithdrawAnnouncement(int id, CurrentUser actor)
        {
            var item = _repository.GetAnnouncement(id) ?? throw new BusinessRuleException("找不到這則公告，請重新整理頁面。");
            if (!_repository.Withdraw(id, _clock.Now))
            {
                throw NotEditable(id, "這則公告已經下架了。");
            }

            _adminActionLogService.LogAction(actor.UserId ?? 0, AnnouncementAuditCodes.WithdrawAnnouncement, AnnouncementAuditCodes.TargetAnnouncement, id,
                $"下架公告「{Shorten(item.Title)}」");
        }

        // ── 前台 ──

        public PagedResult<ResidentAnnouncement> GetVisibleAnnouncements(CurrentUser user, int page = 1, int pageSize = 10)
        {
            page = Math.Max(1, page);
            pageSize = pageSize is >= 1 and <= 50 ? pageSize : 10;
            return _repository.GetVisibleAnnouncements(GetBuildingOf(user), _clock.Now, page, pageSize);
        }

        // 首頁醒目提示用的緊急公告。
        public IReadOnlyList<ResidentAnnouncement> GetVisibleEmergencies(CurrentUser user)
        {
            if (!user.IsAuthenticated)
            {
                return Array.Empty<ResidentAnnouncement>();
            }

            return _repository.GetVisibleEmergencies(GetBuildingOf(user), _clock.Now);
        }

        // ── 規則 ──

        // 狀態由時間算出來：手動下架或過了下架時間 → 已下架；還沒到上架時間 → 排程中；其餘 → 上架中。
        public static string GetStatus(AnnouncementItem item, DateTime now)
        {
            if (item.IsWithdrawn || (item.ExpireAt.HasValue && item.ExpireAt.Value <= now))
            {
                return AnnouncementStatuses.Ended;
            }

            return item.PublishAt > now ? AnnouncementStatuses.Scheduled : AnnouncementStatuses.Active;
        }

        private string? GetBuildingOf(CurrentUser user) =>
            user.UserId is { } userId ? _householdDirectory.GetHouseholdOfUser(userId)?.Building : null;

        // 驗證並整理輸入：去掉前後空白、統一換行、時間取到分鐘、棟別去重複。所有錯誤都是給使用者看的中文。
        // existingBuildings：修改時原本就指定的棟別，視為合法（只檢查新加入的棟別）。
        private NormalizedAnnouncement Normalize(AnnouncementInput? input, DateTime now, IReadOnlyCollection<string>? existingBuildings = null)
        {
            input ??= new AnnouncementInput();

            var title = (input.Title ?? string.Empty).Trim();
            if (title.Length == 0)
            {
                throw new BusinessRuleException("請填寫公告標題。");
            }

            if (title.Length > TitleMaxLength)
            {
                throw new BusinessRuleException($"公告標題最多 {TitleMaxLength} 個字。");
            }

            var content = (input.Content ?? string.Empty).Replace("\r\n", "\n").Trim();
            if (content.Length == 0)
            {
                throw new BusinessRuleException("請填寫公告內容。");
            }

            if (content.Length > ContentMaxLength)
            {
                throw new BusinessRuleException($"公告內容最多 {ContentMaxLength} 個字。");
            }

            if (input.Category is not { } category || !AnnouncementCategories.Names.ContainsKey(category))
            {
                throw new BusinessRuleException("請選擇公告分類。");
            }

            // 沒填上架時間就是「現在」，同樣取到分鐘（往前取整）：資料庫 DATETIME 會把毫秒四捨五入，
            // 不取整的話存進去的時間可能比現在晚幾毫秒，剛發布的公告就會短暫看不到。
            var publishAt = TrimToMinute(input.PublishAt.HasValue ? ToTaiwanTime(input.PublishAt.Value) : now);
            if (publishAt < EarliestTime || publishAt >= LatestTime)
            {
                throw new BusinessRuleException("上架時間不正確，請重新選擇。");
            }

            DateTime? expireAt = input.ExpireAt.HasValue ? TrimToMinute(ToTaiwanTime(input.ExpireAt.Value)) : null;
            if (expireAt.HasValue)
            {
                if (expireAt.Value >= LatestTime)
                {
                    throw new BusinessRuleException("下架時間不正確，請重新選擇。");
                }

                if (expireAt.Value <= publishAt)
                {
                    throw new BusinessRuleException("下架時間必須晚於上架時間。");
                }

                if (expireAt.Value <= now)
                {
                    throw new BusinessRuleException("下架時間已經過了，請設定未來的時間；長期公告請留白。");
                }
            }

            var buildings = (input.Buildings ?? new List<string>())
                .Select(b => (b ?? string.Empty).Trim().ToUpperInvariant())
                .Where(b => b.Length > 0)
                .Distinct()
                .OrderBy(b => b, StringComparer.Ordinal)
                .ToList();
            if (buildings.Count > 0)
            {
                var allowed = GetTargetBuildings().ToHashSet();
                allowed.UnionWith(existingBuildings ?? Array.Empty<string>());
                var unknown = buildings.FirstOrDefault(b => !allowed.Contains(b));
                if (unknown is not null)
                {
                    throw new BusinessRuleException($"「{unknown}」棟目前沒有任何啟用中的戶別，請重新選擇發送對象。");
                }
            }

            return new NormalizedAnnouncement(title, content, category, input.IsPinned, publishAt, expireAt, buildings);
        }

        // 更新或下架影響 0 筆：分辨是「找不到」還是「已下架」，給不同的訊息。
        private BusinessRuleException NotEditable(int id, string withdrawnMessage) =>
            _repository.GetAnnouncement(id) is null
                ? new BusinessRuleException("找不到這則公告，請重新整理頁面。")
                : new BusinessRuleException(withdrawnMessage);

        // API 可能收到帶時區的時間（例如 Swagger 送 2026-12-11T01:00:00Z）：
        // - 結尾是 Z（UTC）→ 換成台灣時間；
        // - 帶 +08:00 這類位移 → System.Text.Json 會先換成主機時間（Local），再換回 UTC 後轉台灣時間，跟主機時區無關；
        // - 沒有時區（網頁的 datetime-local）→ 直接當成台灣時間。
        private static DateTime ToTaiwanTime(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => TaiwanClock.FromUtc(value),
            DateTimeKind.Local => TaiwanClock.FromUtc(value.ToUniversalTime()),
            _ => value
        };

        private static DateTime TrimToMinute(DateTime value) =>
            new(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, DateTimeKind.Unspecified);

        // 操作紀錄的原因欄位最多 255 字：標題太長時截斷，避免整筆紀錄寫不進去。
        private static string Shorten(string title) => title.Length <= 60 ? title : title[..60] + "…";
    }
}
