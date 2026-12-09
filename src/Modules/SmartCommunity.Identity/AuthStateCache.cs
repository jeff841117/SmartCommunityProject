using Microsoft.Extensions.Caching.Memory;

namespace SmartCommunity.Identity
{
    // AuthStateCache：登入狀態快取（每個帳號的啟用狀態、角色、AuthVersion）的鍵與清除方法。
    //
    // 為什麼放在帳號模組：
    // 網站驗證 Cookie 時會快取帳號狀態（見 Web 的 AppAuthentication），
    // 而改密碼、停用帳號這些動作發生在帳號模組，要能立刻清掉快取讓舊登入失效。
    // 兩邊共用這裡的鍵，帳號模組就不用參照網站。
    public static class AuthStateCache
    {
        // 快取鍵；網站寫入與讀取快取時也用這個。
        public static string Key(int userId) => "auth-state:" + userId;

        // 帳號狀態改變後呼叫，讓下一個請求重新查資料庫，不用等快取過期。
        public static void Forget(IMemoryCache cache, int userId)
        {
            cache.Remove(Key(userId));
        }
    }
}
