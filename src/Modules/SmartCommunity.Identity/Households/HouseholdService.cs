using System.Text.RegularExpressions;
using SmartCommunity.SharedKernel.Audit;
using SmartCommunity.SharedKernel.Households;

namespace SmartCommunity.Identity.Households
{
    // HouseholdService：住戶／房號的業務規則（第 4 階段模組一）。
    //
    // - 頁面（Views/Households）與 API（Controllers/Api/HouseholdsApiController）都呼叫這裡，規則與中文訊息只有一套。
    // - 違反規則時丟 BusinessRuleException：API 會回 400 + 這段中文（見 GlobalExceptionHandler）。
    // - 成功的寫入都記一筆管理者操作紀錄（編號見 HouseholdAuditCodes）。
    // - 同時實作 SharedKernel 的 IHouseholdDirectory，讓公告、快遞、帳單模組查詢戶別，而不用參照 Identity。
    //
    // 權限：管理功能的權限由 Controller 的 [Authorize(Policy = Manager)] 擋下；這裡只檢查業務規則。
    public class HouseholdService : IHouseholdDirectory
    {
        // 棟別、門牌：中英文字或數字（門牌可含 -），最多 10 字。樓層：數字，地下樓層用 B1、B2。
        private static readonly Regex BuildingPattern = new(@"^[\p{L}\p{Nd}]{1,10}$", RegexOptions.Compiled);
        private static readonly Regex FloorPattern = new(@"^B?\d{1,3}$", RegexOptions.Compiled);
        private static readonly Regex UnitPattern = new(@"^[\p{L}\p{Nd}\-]{1,10}$", RegexOptions.Compiled);

        private readonly HouseholdRepository _repository;
        private readonly AdminActionLogService _adminActionLogService;

        static HouseholdService()
        {
            HouseholdAuditCodes.RegisterNames();
        }

        public HouseholdService(HouseholdRepository repository, AdminActionLogService adminActionLogService)
        {
            _repository = repository;
            _adminActionLogService = adminActionLogService;
        }

        // ── 查詢 ──

        public HouseholdQueryResult GetHouseholds(HouseholdFilter? filter)
        {
            filter ??= new HouseholdFilter();
            filter.Page = Math.Max(1, filter.Page);
            filter.PageSize = filter.PageSize is < 1 or > 100 ? 20 : filter.PageSize;
            return _repository.GetHouseholds(filter);
        }

        public List<string> GetBuildings() => _repository.GetBuildings();

        public HouseholdDetail GetDetail(int householdId)
        {
            return _repository.GetDetail(householdId) ?? throw NotFound();
        }

        public List<UnassignedAccount> GetUnassignedAccounts(string? keyword) => _repository.GetUnassignedAccounts(keyword);

        // 會員看自己的戶別。戶長與管理員看得到同戶成員（只有帳號名稱與身分）。
        public MyHouseholdView GetMyHousehold(CurrentUser currentUser)
        {
            if (!currentUser.IsAuthenticated || currentUser.UserId is not int userId)
            {
                throw new BusinessRuleException("請先登入。");
            }

            var household = _repository.GetHouseholdOfUser(userId);
            if (household == null)
            {
                return new MyHouseholdView { HasHousehold = false };
            }

            var isHead = _repository.IsHouseholdHead(userId);
            var canSeeMembers = isHead || currentUser.IsManager;
            return new MyHouseholdView
            {
                HasHousehold = true,
                HouseholdId = household.Id,
                Label = household.Label,
                IsHouseholdHead = isHead,
                CanSeeMembers = canSeeMembers,
                Members = canSeeMembers
                    ? _repository.GetMembers(household.Id)
                        .Select(m => new MyHouseholdMember { UserName = m.UserName, IsHouseholdHead = m.IsHouseholdHead })
                        .ToList()
                    : new List<MyHouseholdMember>()
            };
        }

        // ── IHouseholdDirectory（給其他模組用）──

        public HouseholdSummary? GetHouseholdOfUser(int userId) => _repository.GetHouseholdOfUser(userId);

        public IReadOnlyList<HouseholdSummary> GetActiveHouseholds() => _repository.GetActiveHouseholds();

        public IReadOnlyDictionary<int, HouseholdSummary> GetHouseholds(IReadOnlyCollection<int> householdIds) =>
            householdIds.Count == 0
                ? new Dictionary<int, HouseholdSummary>()
                : _repository.GetSummaries(householdIds).ToDictionary(h => h.Id);

        // ── 戶別的新增、修改、停用 ──

        public HouseholdDetail CreateHousehold(HouseholdInput? input, CurrentUser actor)
        {
            var (building, floor, unit) = NormalizeAddress(input);
            int id;
            try
            {
                id = _repository.Create(building, floor, unit);
            }
            catch (DuplicateHouseholdAddressException)
            {
                throw DuplicateAddress(building, floor, unit);
            }

            var label = HouseholdLabel.Format(building, floor, unit);
            Log(actor, HouseholdAuditCodes.CreateHousehold, id, $"新增戶別 {label}");
            return GetDetail(id);
        }

        public HouseholdDetail UpdateHousehold(int householdId, HouseholdInput? input, CurrentUser actor)
        {
            var before = _repository.GetSummary(householdId) ?? throw NotFound();
            var (building, floor, unit) = NormalizeAddress(input);

            try
            {
                if (_repository.Update(householdId, building, floor, unit) == 0)
                {
                    throw NotFound();
                }
            }
            catch (DuplicateHouseholdAddressException)
            {
                throw DuplicateAddress(building, floor, unit);
            }

            var after = HouseholdLabel.Format(building, floor, unit);
            Log(actor, HouseholdAuditCodes.UpdateHousehold, householdId, $"修改門牌：{before.Label} → {after}");
            return GetDetail(householdId);
        }

        public void DeactivateHousehold(int householdId, CurrentUser actor)
        {
            var detail = GetDetail(householdId);
            if (!detail.IsActive)
            {
                throw new BusinessRuleException("這一戶已經是停用狀態。");
            }

            if (detail.Members.Count > 0)
            {
                throw new BusinessRuleException($"這一戶還有 {detail.Members.Count} 位成員，請先移出所有成員再停用。");
            }

            if (_repository.Deactivate(householdId) == 0)
            {
                throw ConcurrentChange();
            }

            Log(actor, HouseholdAuditCodes.DeactivateHousehold, householdId, $"停用戶別 {detail.Label}");
        }

        public void ActivateHousehold(int householdId, CurrentUser actor)
        {
            var detail = GetDetail(householdId);
            if (detail.IsActive)
            {
                throw new BusinessRuleException("這一戶已經是啟用狀態。");
            }

            if (_repository.Activate(householdId) == 0)
            {
                throw ConcurrentChange();
            }

            Log(actor, HouseholdAuditCodes.ActivateHousehold, householdId, $"啟用戶別 {detail.Label}");
        }

        // ── 成員 ──

        public HouseholdDetail AddMember(int householdId, AddHouseholdMemberInput? input, CurrentUser actor)
        {
            var detail = GetDetail(householdId);
            var userName = input?.UserName?.Trim();
            if (string.IsNullOrEmpty(userName))
            {
                throw new BusinessRuleException("請輸入要加入的帳號。");
            }

            if (!detail.IsActive)
            {
                throw new BusinessRuleException("這一戶已停用，不能加入成員。");
            }

            var account = _repository.FindAccount(userName)
                ?? throw new BusinessRuleException($"找不到帳號「{userName}」。");
            if (!account.IsActive)
            {
                throw new BusinessRuleException($"帳號「{account.UserName}」已停用，不能加入住戶。");
            }

            if (account.HouseholdId == householdId)
            {
                throw new BusinessRuleException($"帳號「{account.UserName}」已經是這一戶的成員。");
            }

            if (account.HouseholdId is int otherId)
            {
                var other = _repository.GetSummary(otherId);
                throw new BusinessRuleException($"帳號「{account.UserName}」已經屬於 {other?.Label ?? "其他戶別"}，請先從原本的戶別移出。");
            }

            if (_repository.AddMember(householdId, account.UserId) == 0)
            {
                throw ConcurrentChange();
            }

            Log(actor, HouseholdAuditCodes.AddMember, householdId, $"帳號 {account.UserName} 加入 {detail.Label}");
            return GetDetail(householdId);
        }

        public HouseholdDetail RemoveMember(int householdId, int userId, CurrentUser actor)
        {
            var detail = GetDetail(householdId);
            var member = detail.Members.FirstOrDefault(m => m.UserId == userId) ?? throw NotMember();

            if (_repository.RemoveMember(householdId, userId) == 0)
            {
                throw ConcurrentChange();
            }

            var headNote = member.IsHouseholdHead ? "（原為戶長）" : string.Empty;
            Log(actor, HouseholdAuditCodes.RemoveMember, householdId, $"帳號 {member.UserName}{headNote} 移出 {detail.Label}");
            return GetDetail(householdId);
        }

        public HouseholdDetail SetHead(int householdId, SetHouseholdHeadInput? input, CurrentUser actor)
        {
            var detail = GetDetail(householdId);
            var userId = input?.UserId ?? 0;
            var member = detail.Members.FirstOrDefault(m => m.UserId == userId) ?? throw NotMember();
            if (member.IsHouseholdHead)
            {
                throw new BusinessRuleException($"帳號「{member.UserName}」已經是戶長。");
            }

            if (!_repository.SetHead(householdId, userId))
            {
                throw NotMember();
            }

            Log(actor, HouseholdAuditCodes.SetHead, householdId, $"指定 {member.UserName} 為 {detail.Label} 戶長");
            return GetDetail(householdId);
        }

        // ── 共用 ──

        // 統一格式：去掉前後空白、英文轉大寫；樓層去掉尾端的「F」或「樓」（輸入 5F、5樓、5 都存成 5）。
        private static (string Building, string Floor, string Unit) NormalizeAddress(HouseholdInput? input)
        {
            // API 沒帶 body 時 input 是 null，當成全部沒填。
            input ??= new HouseholdInput();
            var building = (input.Building ?? string.Empty).Trim().ToUpperInvariant();
            var floor = (input.Floor ?? string.Empty).Trim().ToUpperInvariant();
            var unit = (input.Unit ?? string.Empty).Trim().ToUpperInvariant();

            if (floor.EndsWith("F", StringComparison.Ordinal) || floor.EndsWith("樓", StringComparison.Ordinal))
            {
                floor = floor[..^1].Trim();
            }

            if (building.Length == 0 || floor.Length == 0 || unit.Length == 0)
            {
                throw new BusinessRuleException("請填寫棟別、樓層與門牌。");
            }

            if (!BuildingPattern.IsMatch(building))
            {
                throw new BusinessRuleException("棟別只能是中英文字或數字，最多 10 個字，例如 A 或 甲。");
            }

            if (!FloorPattern.IsMatch(floor))
            {
                throw new BusinessRuleException("樓層請輸入數字，例如 5；地下樓層用 B1、B2。");
            }

            if (!UnitPattern.IsMatch(unit))
            {
                throw new BusinessRuleException("門牌只能是中英文字、數字或 -，最多 10 個字，例如 2 或 2-1。");
            }

            return (building, floor, unit);
        }

        private void Log(CurrentUser actor, int actionType, int householdId, string reason)
        {
            _adminActionLogService.LogAction(actor.UserId ?? 0, actionType, HouseholdAuditCodes.TargetHousehold, householdId, reason);
        }

        private static BusinessRuleException NotFound() => new("找不到這一戶，請重新整理頁面。");

        private static BusinessRuleException NotMember() => new("這個帳號不是這一戶的成員，請重新整理頁面。");

        private static BusinessRuleException DuplicateAddress(string building, string floor, string unit) =>
            new($"{HouseholdLabel.Format(building, floor, unit)} 已經建立過了，同一個門牌不能重複。");

        private static BusinessRuleException ConcurrentChange() =>
            new("資料剛被其他管理員修改，請重新整理頁面後再試一次。");
    }
}
