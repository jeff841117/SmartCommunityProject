namespace SmartCommunity.SharedKernel.Households
{
    // 戶別查詢介面：讓其他模組（公告、快遞、帳單）知道「某個帳號住哪一戶」「目前有哪些戶」，
    // 卻不用參照 Identity 模組（模組之間不互相參照，見 docs/PHASE4_NEW_MODULES_PLAN.md）。
    //
    // 實作在 Identity 模組的 HouseholdService，由 AddIdentityModule 註冊到 DI。
    // 之後其他模組需要更多戶別資訊（例如依棟別列出戶），在這裡加方法，再到 HouseholdService 實作。
    public interface IHouseholdDirectory
    {
        // 帳號目前所屬的戶別；沒有綁定戶別時回 null。
        HouseholdSummary? GetHouseholdOfUser(int userId);

        // 所有啟用中的戶別，依棟別、樓層、門牌排序（例如帳單批次產生時使用）。
        IReadOnlyList<HouseholdSummary> GetActiveHouseholds();

        // 依編號查多戶（包含已停用的戶）：列表要顯示歷史紀錄的戶別名稱時使用（例如快遞紀錄）。
        // 查不到的編號不會出現在結果裡。
        IReadOnlyDictionary<int, HouseholdSummary> GetHouseholds(IReadOnlyCollection<int> householdIds);
    }

    // 戶別的精簡資料：只放其他模組需要的欄位。
    public sealed record HouseholdSummary(int Id, string Building, string Floor, string Unit)
    {
        // 顯示用名稱，例如「A 棟 5F-2」。全站統一用這個格式。
        public string Label => HouseholdLabel.Format(Building, Floor, Unit);
    }

    public static class HouseholdLabel
    {
        public static string Format(string building, string floor, string unit)
        {
            return $"{building} 棟 {floor}F-{unit}";
        }
    }
}
