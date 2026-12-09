using Microsoft.Data.SqlClient;
using sql.Models;
using System.Collections.Concurrent;
using System.Data;

namespace sql.Repositories
{
    // EquipmentLock：同一台設備的「檢查名額 → 寫入」流程，一次只允許一個請求執行。
    //
    // 為什麼需要：
    // 預約流程是「先查目前幾人在用，再決定新增使用中或排隊」。
    // 兩個請求同時執行時，兩邊都會查到「還有 1 個空位」，結果兩筆都寫成使用中，造成超賣。
    // 並行測試實測：20 人搶 1 個名額，沒有鎖時會有 18 人同時開始使用。
    //
    // 怎麼做：
    // 使用 SQL Server 的 sp_getapplock，以「equipment:設備編號」當鎖名稱。
    // 鎖放在資料庫端，所以就算之後網站開多個實例（例如 pm2 cluster），也一樣有效。
    // 不同設備的鎖互不影響，只有搶同一台設備的請求需要排隊等待。
    //
    // 使用方式：
    //   using var equipmentLock = EquipmentLock.Acquire(_dbManager, equipmentId);
    //   ……檢查名額、寫入預約或排隊……
    // 離開 using 區塊就會自動釋放鎖。
    //
    // 可重入：同一條執行緒已經拿到某台設備的鎖時，再呼叫 Acquire 不會卡住自己
    // （例如到點流轉的流程裡又觸發排隊補位）。
    //
    // 為什麼用「執行緒」判斷，而不是 AsyncLocal：
    // AsyncLocal 會被持有鎖期間啟動的子工作（Task.Run 等）繼承，子工作會誤以為自己也持有鎖而直接進入，
    // 等於讓兩條執行緒同時進入臨界區（測試「另一條流程在鎖釋放前拿不到同一台設備的鎖」曾抓到這個問題）。
    // 目前預約流程全部是同步程式碼，同一個請求從頭到尾都在同一條執行緒上，用執行緒判斷最準確。
    // 注意：若之後把臨界區改成 async/await，續行可能換到別的執行緒，會被當成「別人」而排隊等待，
    // 最多等到逾時後丟出 EquipmentBusyException——這是安全的失敗方式，不會造成超賣。
    //
    // 之後若要擴充：其他「先查再寫」的流程（例如調整未來預約時段）也應該包在這把鎖裡。
    public sealed class EquipmentLock : IDisposable
    {
        // 等待鎖的最長時間。正常情況下臨界區只有數十毫秒，超過這個時間代表系統異常忙碌。
        private const int LockTimeoutMilliseconds = 15000;

        // 記錄每台設備目前由哪一條執行緒持有（同一個網站行程內），用來支援可重入。
        // 因為下面的程式內號碼牌保證每台設備同時只有一個持有者，所以一台設備只需要記一個執行緒編號。
        private static readonly ConcurrentDictionary<byte, int> OwnerThreads = new();

        // 程式內每台設備一個「號碼牌」，同一個網站行程裡先在這裡排隊，排到了才去資料庫拿鎖。
        // 原因：如果大家都直接去資料庫等鎖，每個等待者都會佔住一條資料庫連線（連線池預設上限 100）。
        // 同一台設備同時湧入上百個請求時，連線全被等待者佔滿，拿到鎖的人反而開不了新連線做事，
        // 全體卡到逾時。先在程式內排隊，任何時刻每台設備最多只有一個請求佔用資料庫連線等鎖。
        // 資料庫鎖仍然保留，用來擋「多個網站實例」之間的同時操作。
        private static readonly ConcurrentDictionary<byte, SemaphoreSlim> LocalGates = new();

        private readonly SqlConnection? _connection;
        private readonly SemaphoreSlim? _localGate;
        private readonly byte _equipmentId;
        private bool _disposed;

        private EquipmentLock(SqlConnection? connection, SemaphoreSlim? localGate, byte equipmentId)
        {
            _connection = connection;
            _localGate = localGate;
            _equipmentId = equipmentId;
        }

        // 目前這條執行緒是否已持有指定設備的鎖（給測試與除錯使用）。
        public static bool IsHeldByCurrentThread(byte equipmentId)
        {
            return OwnerThreads.TryGetValue(equipmentId, out var ownerThreadId)
                   && ownerThreadId == Environment.CurrentManagedThreadId;
        }

        public static EquipmentLock Acquire(DBmanager dbManager, byte equipmentId)
        {
            if (IsHeldByCurrentThread(equipmentId))
            {
                // 已經持有同一台設備的鎖：回傳一個什麼都不做的物件，避免自己等自己。
                return new EquipmentLock(null, null, equipmentId);
            }

            // 第一關：程式內排隊（不佔資料庫連線）。
            var localGate = LocalGates.GetOrAdd(equipmentId, _ => new SemaphoreSlim(1, 1));
            if (!localGate.Wait(LockTimeoutMilliseconds))
            {
                throw new EquipmentBusyException();
            }

            // 第二關：資料庫鎖。鎖綁在這條獨立連線上（LockOwner = Session），連線關閉時 SQL Server 也會自動釋放，
            // 所以就算程式中途當掉，也不會留下永遠解不開的鎖。
            var connection = dbManager.CreateConnection();
            try
            {
                connection.Open();

                using var command = new SqlCommand("sp_getapplock", connection)
                {
                    CommandType = CommandType.StoredProcedure,
                    CommandTimeout = LockTimeoutMilliseconds / 1000 + 5
                };
                command.Parameters.AddWithValue("@Resource", GetResourceName(equipmentId));
                command.Parameters.AddWithValue("@LockMode", "Exclusive");
                command.Parameters.AddWithValue("@LockOwner", "Session");
                command.Parameters.AddWithValue("@LockTimeout", LockTimeoutMilliseconds);
                var returnValue = command.Parameters.Add("@ReturnValue", SqlDbType.Int);
                returnValue.Direction = ParameterDirection.ReturnValue;
                command.ExecuteNonQuery();

                // sp_getapplock 回傳 0 或 1 代表成功；負數代表逾時、死結或錯誤。
                if ((int)returnValue.Value < 0)
                {
                    throw new EquipmentBusyException();
                }
            }
            catch
            {
                connection.Dispose();
                localGate.Release();
                throw;
            }

            OwnerThreads[equipmentId] = Environment.CurrentManagedThreadId;
            return new EquipmentLock(connection, localGate, equipmentId);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // 可重入時拿到的是空殼，不需要釋放任何東西。
            if (_connection == null)
            {
                return;
            }

            // 先清掉持有者紀錄，再放鎖；下一位拿到號碼牌時會寫入自己的執行緒編號。
            OwnerThreads.TryRemove(_equipmentId, out _);

            try
            {
                using var command = new SqlCommand("sp_releaseapplock", _connection)
                {
                    CommandType = CommandType.StoredProcedure
                };
                command.Parameters.AddWithValue("@Resource", GetResourceName(_equipmentId));
                command.Parameters.AddWithValue("@LockOwner", "Session");
                command.ExecuteNonQuery();
            }
            catch (SqlException)
            {
                // 釋放失敗（例如連線已中斷）時，不能讓這條連線回到連線池：
                // 連線池裡的連線不會真的關閉，鎖會跟著它一直留著。
                // ClearPool 會讓這條實體連線被丟棄，SQL Server 才會釋放 Session 鎖。
                SqlConnection.ClearPool(_connection);
            }
            finally
            {
                _connection.Dispose();
                // 資料庫鎖放掉之後，才讓程式內下一位排隊的請求進來。
                _localGate?.Release();
            }
        }

        private static string GetResourceName(byte equipmentId) => $"equipment:{equipmentId}";
    }

    // 等不到設備鎖時丟出的例外。獨立成一個型別，呼叫端才能精準辨識，
    // 不會和 SqlClient 等框架丟出的 InvalidOperationException（英文訊息）混在一起。
    public sealed class EquipmentBusyException : BusinessRuleException
    {
        public EquipmentBusyException()
            : base("目前使用人數較多，請稍後再試。")
        {
        }
    }
}
