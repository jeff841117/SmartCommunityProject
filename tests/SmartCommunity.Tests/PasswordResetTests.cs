using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;

namespace SmartCommunity.Tests
{
    // 忘記密碼的安全規則：
    // 1. 驗證碼錯誤次數以帳號計算，換全形字元、大小寫都不能多拿額度。
    // 2. 正式環境不論帳號存不存在，申請結果完全相同，寄信交給背景佇列。
    [Collection("Database")]
    public class PasswordResetTests
    {
        private const string TestEmail = "reset_test_user@example.com";
        private const string TestUserName = "reset_test_user";

        [Fact]
        public void 把email換成全形或大寫_錯誤次數仍算在同一個帳號上()
        {
            CreateTestAccount();
            var (service, queue) = CreateService("Production");

            Assert.True(service.RequestPasswordReset(TestEmail).Success);
            var realCode = TakeQueuedCode(queue);
            var wrongCode = realCode == "000000" ? "111111" : "000000";

            // 5 種寫法：資料庫比對都會對到同一個帳號。
            var variants = new[]
            {
                TestEmail,
                "ｒeset_test_user@example.com",
                "RESET_TEST_USER@EXAMPLE.COM",
                "reset_ｔest_user@example.com",
                "reset_test_user＠example.com"
            };

            foreach (var variant in variants)
            {
                Assert.False(service.ResetPassword(variant, wrongCode, "NewPassword!1").Success);
            }

            // 錯滿 5 次後，就算換另一種寫法、輸入正確驗證碼，也不可以重設成功，
            // 而且那組驗證碼已被作廢（狀態 4），不會留下可用的驗證碼。
            var afterLimit = service.ResetPassword("reset_test_useｒ@example.com", realCode, "NewPassword!1");
            Assert.False(afterLimit.Success);
            Assert.Equal(0, CountActiveCodes());
        }

        [Fact]
        public void 正式環境_帳號存在與不存在的申請結果完全相同_寄信改走背景佇列()
        {
            CreateTestAccount();
            var (service, queue) = CreateService("Production");

            var existing = service.RequestPasswordReset("ＲESET_TEST_USER@example.com");
            var missing = service.RequestPasswordReset("nobody_reset_test@example.com");

            Assert.Equal(missing.Success, existing.Success);
            Assert.Equal(missing.Message, existing.Message);
            Assert.Equal(missing.DebugCode, existing.DebugCode);
            Assert.Equal(missing.ExpiredAt, existing.ExpiredAt);
            Assert.Equal(string.Empty, existing.DebugCode);

            // 只有存在的帳號會排進寄信佇列，而且收件地址是資料庫裡的 email，不是輸入的全形寫法。
            Assert.True(TryTakeQueued(queue, out var request));
            Assert.Equal(TestEmail, request!.Email);
            Assert.False(TryTakeQueued(queue, out _));
        }

        // 第二步（重設密碼）不可以用來列舉帳號：
        // 先用另一個不存在的 email 把次數用完，再分別對「存在」和「不存在」的 email 猜驗證碼，
        // 每一次的回應都必須完全相同。
        [Fact]
        public void 重設密碼的錯誤訊息_不會因為帳號存不存在而不同()
        {
            CreateTestAccount();
            var (service, _) = CreateService("Production");

            for (var i = 0; i < AccountService.MaxPasswordResetAttempts + 1; i++)
            {
                service.ResetPassword("someone_else_missing@example.com", "000000", "NewPassword!1");
            }

            for (var i = 0; i < AccountService.MaxPasswordResetAttempts + 1; i++)
            {
                var existing = service.ResetPassword(TestEmail, "000000", "NewPassword!1");
                var missing = service.ResetPassword("nobody_reset_test@example.com", "000000", "NewPassword!1");
                Assert.Equal(missing.Success, existing.Success);
                Assert.Equal(missing.Message, existing.Message);

                // 審查找到的繞法：email 前加空白，資料庫查不到帳號、計數卻記在另一個鍵上。
                var paddedExisting = service.ResetPassword(" " + TestEmail, "000000", "NewPassword!1");
                Assert.Equal(missing.Message, paddedExisting.Message);
            }
        }

        private static int CountActiveCodes()
        {
            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                SELECT COUNT(*) FROM PasswordResetCodes
                WHERE Status = 1 AND UserId = (SELECT id FROM member WHERE userName = @UserName)", connection);
            command.Parameters.AddWithValue("@UserName", TestUserName);
            return Convert.ToInt32(command.ExecuteScalar());
        }

        private static (AccountService Service, PasswordResetEmailQueue Queue) CreateService(string environmentName)
        {
            var dbManager = new DBmanager(TestDatabase.ConnectionString);
            var environment = new FakeEnvironment(environmentName);
            var options = Options.Create(new PasswordResetEmailOptions { EnablePythonBridge = false });
            var bridge = new PasswordResetEmailBridge(environment, options);
            var queue = new PasswordResetEmailQueue(NullLogger<PasswordResetEmailQueue>.Instance);
            var service = new AccountService(
                new AccountRepository(dbManager),
                bridge,
                environment,
                options,
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<AccountService>.Instance,
                queue);
            return (service, queue);
        }

        private static string TakeQueuedCode(PasswordResetEmailQueue queue)
        {
            Assert.True(TryTakeQueued(queue, out var request));
            return request!.VerificationCode;
        }

        private static bool TryTakeQueued(PasswordResetEmailQueue queue, out PasswordResetEmailRequest? request)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try
            {
                var enumerator = queue.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
                if (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                {
                    request = enumerator.Current;
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
            }

            request = null;
            return false;
        }

        // 每次測試都重建同一個測試帳號，並清掉它的驗證碼紀錄。
        private static void CreateTestAccount()
        {
            // 先讓網站自己的 schema 檢查跑過一次（測試資料庫可能缺欄位）。
            new AccountRepository(new DBmanager(TestDatabase.ConnectionString)).GetAccountByEmail(TestEmail);

            using var connection = new SqlConnection(TestDatabase.ConnectionString);
            connection.Open();
            using var command = new SqlCommand(@"
                DELETE FROM PasswordResetCodes WHERE UserId IN (SELECT id FROM member WHERE email = @Email OR userName = @UserName);
                DELETE FROM member WHERE email = @Email OR userName = @UserName;
                INSERT INTO member(userName, password, age, email, phone, role, isActive)
                VALUES(@UserName, 'not-a-real-password', 30, @Email, '0900000000', 'user', 1);", connection);
            command.Parameters.AddWithValue("@Email", TestEmail);
            command.Parameters.AddWithValue("@UserName", TestUserName);
            command.ExecuteNonQuery();
        }

        private sealed class FakeEnvironment : IWebHostEnvironment
        {
            public FakeEnvironment(string environmentName)
            {
                EnvironmentName = environmentName;
            }

            public string EnvironmentName { get; set; }
            public string ApplicationName { get; set; } = "sql";
            public string WebRootPath { get; set; } = string.Empty;
            public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
            public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }
    }
}
