using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using sql.Models;
using sql.Repositories;
using System.Security.Cryptography;

namespace sql.Services
{
    public class AccountService
    {
        private readonly AccountRepository _accountRepository;                              //注入帳號資料存取層，負責讀寫會員帳號相關資料
        private readonly PasswordResetEmailBridge _passwordResetEmailBridge;                //注入密碼重設寄信橋接服務，負責串接寄送重設郵件流程
        private readonly IWebHostEnvironment _environment;                                  //注入網站執行環境資訊，用來判斷目前是開發、測試或正式環境
        private readonly PasswordResetEmailOptions _passwordResetEmailOptions;              //注入密碼重設寄信設定，集中管理寄信相關參數
        private readonly IMemoryCache _memoryCache;                                         //記錄每個電子郵箱的驗證碼錯誤次數
        private readonly ILogger<AccountService> _logger;                                   //例外細節只寫進 log，不回給使用者
        private readonly PasswordResetEmailQueue _passwordResetEmailQueue;                  //正式環境把寄信交給背景處理，回應時間不會因帳號存不存在而不同

        // 忘記密碼申請不論帳號存不存在、是否停用，都回這同一句。
        // 原因：如果訊息不同，攻擊者就能用這個頁面確認某個 email 有沒有註冊。
        private const string PasswordResetRequestedMessage = "如果這個電子郵箱已註冊，驗證碼已寄出，10 分鐘內有效。";

        // 同一個電子郵箱的驗證碼最多錯幾次。
        // 6 位數驗證碼只有一百萬種組合，不限制次數就能在 10 分鐘內暴力猜中。
        // 錯滿次數後，該帳號目前有效的驗證碼會全部作廢，必須重新申請。
        // 這份計數存在記憶體，網站重啟會歸零；若之後改成多台主機，需改存資料庫或分散式快取。
        public const int MaxPasswordResetAttempts = 5;

        // 驗證碼錯誤、錯誤次數用完，一律回這同一句，不顯示剩餘次數。
        // 原因：剩餘次數或「次數過多」的提示，會因為帳號存不存在而出現差異
        // （例如在 email 前加空白，資料庫查不到帳號，計數卻記在另一個鍵上），攻擊者就能藉此判斷帳號是否存在。
        // 固定訊息讓回應不帶任何可比較的資訊；真正的使用者只要重新申請驗證碼即可。
        private const string PasswordResetCodeFailedMessage = "驗證碼錯誤或已失效，請確認後再試，或重新申請驗證碼。";
        private static readonly TimeSpan PasswordResetAttemptWindow = TimeSpan.FromMinutes(15);

        private readonly TaiwanClock _clock;

        public AccountService(
            AccountRepository accountRepository,                                            //接收帳號資料存取層實例，供服務內部操作帳號資料
            PasswordResetEmailBridge passwordResetEmailBridge,                              //接收密碼重設寄信橋接服務實例，供後續發送重設郵件
            IWebHostEnvironment environment,                                                //接收網站執行環境資訊，供流程判斷環境用途
            IOptions<PasswordResetEmailOptions> passwordResetEmailOptions,                  //接收設定綁定後的密碼重設寄信選項
            IMemoryCache memoryCache,
            ILogger<AccountService> logger,
            PasswordResetEmailQueue passwordResetEmailQueue,
            TaiwanClock? clock = null)
        {
            _clock = clock ?? TaiwanClock.System;   // 台灣時間來源（見 Services/TaiwanClock.cs）
            _accountRepository = accountRepository;                                         //把注入的帳號資料存取層保存到欄位，供其他方法重複使用
            _passwordResetEmailBridge = passwordResetEmailBridge;                           //把注入的寄信橋接服務保存到欄位，供密碼重設流程使用
            _environment = environment;                                                     //把目前網站環境資訊保存到欄位，方便後續判斷執行環境
            _passwordResetEmailOptions = passwordResetEmailOptions.Value;                   //取出實際的寄信設定內容並保存，後續可直接讀取各項配置值
            _memoryCache = memoryCache;
            _logger = logger;
            _passwordResetEmailQueue = passwordResetEmailQueue;
        }

        public List<account> GetAllAccounts()                                               //取得全部帳號資料，通常用於後台管理或資料查詢
        {
            return _accountRepository.GetAllAccounts();                                     //直接透過帳號資料存取層讀取所有帳號清單
        }

        // 用帳號編號查單一帳號（找不到回 null），後台操作指定帳號時使用。
        public account? GetAccountById(int id)
        {
            return _accountRepository.GetAccountById(id);
        }

        public AccountManagementQueryResult GetAccounts(AccountManagementFilter filter)     //依照查詢條件取得帳號管理列表結果
        {
            return _accountRepository.GetAccounts(filter);                                  //把篩選條件交給資料存取層，回傳符合條件的帳號查詢結果
        }

        public AccountLoginResult ValidateLogin(string username, string password)           //驗證使用者輸入的帳號密碼是否正確，並回傳登入結果
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)) //如果帳號或密碼是空白，代表登入資料未填完整
            {
                return new AccountLoginResult                                               //建立一個登入失敗結果物件回傳給呼叫端
                {
                    Success = false,                                                        //標記這次登入驗證失敗
                    ErrorMessage = "請輸入帳號與密碼"
                };
            }

            var user = _accountRepository.GetAccountByUserName(username);                   //依帳號名稱到資料庫查詢對應的使用者資料
            if (user == null)                                                               //如果查不到這個帳號，代表帳號不存在或輸入錯誤
            {
                return InvalidLogin();                                                      //直接回傳統一的登入失敗結果，避免暴露過多帳號資訊
            }

            if (!user.isActive)                                                             //如果帳號狀態不是啟用中，代表該帳號目前不可登入
            {
                return new AccountLoginResult                                               //建立帳號異常的登入結果回傳給前端
                {
                    Success = false,
                    ErrorMessage = "該帳號異常，請聯絡管理員"
                };
            }

            if (PasswordHashHelper.LooksHashed(user.password))                              //先判斷資料庫中的密碼是否已經是雜湊格式
            {
                var result = PasswordHashHelper.VerifyPassword(user, password);             //用雜湊驗證工具比對使用者輸入的密碼是否正確
                if (result is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded)//如果密碼驗證成功，或雖然成功但建議重新雜湊，都視為可正常登入
                {
                    return new AccountLoginResult { Success = true, User = user };          //回傳登入成功結果，並附上目前使用者資料
                }

                return InvalidLogin();
            }

            if (!string.Equals(user.password, password, StringComparison.Ordinal))          //如果目前仍是舊版明碼密碼，比對輸入值是否與資料庫內容完全一致
            {
                return InvalidLogin();
            }

            // 舊資料若仍是明文密碼，登入成功後立即升級成雜湊。
            var upgradedHash = PasswordHashHelper.HashPassword(user, password);             //把目前通過驗證的舊版明碼密碼升級成雜湊後的新密碼格式
            _accountRepository.UpdatePasswordByUserId(user.id, upgradedHash);               //將升級後的雜湊密碼寫回資料庫，讓後續登入改用較安全的驗證方式
            user.password = upgradedHash;                                                   //同步更新記憶體中的使用者密碼欄位，避免後續流程仍使用舊值

            return new AccountLoginResult                                                   //建立登入成功結果，並把已更新的使用者資料一起回傳
            {
                Success = true,                                                             //標記本次登入驗證成功
                User = user                                                                 //附上目前登入者資料，供後續 Session 建立或權限判斷使用
            };
        }

        public ForgotPasswordRequestResult RequestPasswordReset(string email)               //處理忘記密碼申請，依電子郵箱建立重設流程
        {
            if (string.IsNullOrWhiteSpace(email))                                           //如果電子郵箱是空白，就無法確認要寄送給哪個帳號
            {
                return new ForgotPasswordRequestResult                                      //建立申請失敗結果並回傳
                {
                    Success = false,
                    Message = "請輸入電子郵箱"
                };
            }

            try
            {
                var user = _accountRepository.GetAccountByEmail(email);                     //依照使用者輸入的電子郵箱查詢對應的帳號資料

                // 帳號不存在或已停用：不寄信，但回傳和成功時相同的訊息，避免洩漏帳號是否存在。
                if (user == null || !user.isActive)
                {
                    return new ForgotPasswordRequestResult
                    {
                        Success = true,
                        Message = PasswordResetRequestedMessage
                    };
                }

                // 之後的寄信、驗證碼紀錄一律使用資料庫裡的 email，不用使用者輸入的字串：
                // 資料庫比對不分大小寫、也不分全形半形，輸入「ａbc@x.com」也會查到 abc@x.com 這個帳號，
                // 用輸入值寄信會寄到一個不存在的全形地址。
                email = user.email;

                // 重新申請驗證碼時，錯誤次數歸零。
                _memoryCache.Remove(GetPasswordResetAttemptKey(user.id));

                var verificationCode = GenerateSixDigitCode();                              //產生一組六位數驗證碼，供本次密碼重設流程使用
                var expiredAt = _clock.Now.AddMinutes(10);                                //設定驗證碼有效期限為現在起十分鐘內，避免驗證碼長時間可用

                _accountRepository.CancelActivePasswordResetCodes(user.id, email);          //先把這個帳號目前尚未失效的重設驗證碼標記停用，避免多組驗證碼同時有效
                _accountRepository.CreatePasswordResetCode(new PasswordResetCodeRecord      //建立新的密碼重設驗證碼紀錄，寫入資料庫供後續比對
                {
                    UserId = user.id,                                                       //記錄這組驗證碼所屬的使用者 Id
                    Email = email,
                    Code = verificationCode,                                                //儲存實際產生的驗證碼內容
                    ExpiredAt = expiredAt,                                                  //儲存驗證碼到期時間，供驗證時判斷是否失效
                    Status = 1                                                              //標記這組驗證碼目前為啟用中狀態
                });

                var emailRequest = new PasswordResetEmailRequest
                {
                    UserId = user.id,
                    Email = email,
                    UserName = user.userName,
                    VerificationCode = verificationCode,
                    ExpiredAt = expiredAt
                };

                if (!_environment.IsDevelopment())
                {
                    // 正式環境：寄信交給背景處理，馬上回傳統一訊息。
                    // 原因：寄信要等 Python / SMTP 數秒，若在這裡等，「帳號存在」的回應會明顯比「帳號不存在」慢，
                    // 攻擊者量回應時間就能判斷 email 有沒有註冊；寄信失敗時回不同結果也一樣會洩漏。
                    // 寄信失敗的處理（作廢驗證碼、寫 log）在 PasswordResetEmailWorker 裡。
                    _passwordResetEmailQueue.Enqueue(emailRequest);
                    return new ForgotPasswordRequestResult
                    {
                        Success = true,
                        Message = PasswordResetRequestedMessage
                    };
                }

                // 開發環境：維持同步寄信，寄信備援時可以把驗證碼顯示在畫面上，方便本機測試。
                var emailResult = _passwordResetEmailBridge.SendResetCodeEmail(emailRequest);

                if (!emailResult.Success)
                {
                    // 信沒寄出去，剛建立的驗證碼也作廢，避免留下一組沒人收到的有效驗證碼。
                    _accountRepository.CancelActivePasswordResetCodes(user.id, email);
                    return new ForgotPasswordRequestResult
                    {
                        Success = false,
                        Message = emailResult.Message
                    };
                }

                return new ForgotPasswordRequestResult
                {
                    Success = true,
                    Message = PasswordResetRequestedMessage,
                    // 驗證碼只在開發環境顯示在畫面上，方便本機測試。
                    // 正式環境絕對不可以回傳：否則任何人輸入別人的 email 就能拿到驗證碼、重設對方密碼。
                    DebugCode = _environment.IsDevelopment() && emailResult.UsedFallback ? verificationCode : string.Empty,
                    ExpiredAt = expiredAt
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "處理忘記密碼申請時發生錯誤");
                return new ForgotPasswordRequestResult
                {
                    Success = false,
                    Message = "目前無法處理忘記密碼申請，請稍後再試或聯絡管理員。"
                };
            }
        }

        public ResetPasswordResult ResetPassword(string email, string code, string newPassword)
        {
            if (string.IsNullOrWhiteSpace(email) ||
                string.IsNullOrWhiteSpace(code) ||
                string.IsNullOrWhiteSpace(newPassword))
            {
                return new ResetPasswordResult
                {
                    Success = false,
                    Message = "請確認電子郵箱、驗證碼與新密碼都已填寫"
                };
            }

            try
            {
                // 錯誤次數以「帳號」為單位計算，不是以輸入的 email 字串：
                // 資料庫比對 email 時不分大小寫、全形半形，若用字串計算，把任一字母換成全形就多出一組 5 次額度。
                // 查不到帳號時，改用「正規化後的 email」各自計數，讓不存在的帳號和存在的帳號表現完全一樣
                // （同樣錯 5 次才鎖、剩餘次數一樣），否則從錯誤訊息的差異就能判斷帳號是否存在。
                var accountForAttempts = _accountRepository.GetAccountByEmail(email);
                var attemptKey = GetPasswordResetAttemptKey(accountForAttempts?.id, email);
                var failedAttempts = _memoryCache.Get<int?>(attemptKey) ?? 0;
                if (failedAttempts >= MaxPasswordResetAttempts)
                {
                    return new ResetPasswordResult
                    {
                        Success = false,
                        Message = PasswordResetCodeFailedMessage
                    };
                }

                var resetCode = _accountRepository.GetLatestPasswordResetCode(email, code);
                if (resetCode == null)
                {
                    failedAttempts++;
                    _memoryCache.Set(attemptKey, failedAttempts, PasswordResetAttemptWindow);

                    if (failedAttempts >= MaxPasswordResetAttempts)
                    {
                        // 錯滿次數：把這個帳號目前有效的驗證碼全部作廢，猜對也沒用了。
                        if (accountForAttempts != null)
                        {
                            _accountRepository.CancelActivePasswordResetCodes(accountForAttempts.id, accountForAttempts.email);
                        }

                        return new ResetPasswordResult
                        {
                            Success = false,
                            Message = PasswordResetCodeFailedMessage
                        };
                    }

                    return new ResetPasswordResult
                    {
                        Success = false,
                        Message = PasswordResetCodeFailedMessage
                    };
                }

                if (resetCode.Status == 2)
                {
                    return new ResetPasswordResult
                    {
                        Success = false,
                        Message = "這組驗證碼已使用過"
                    };
                }

                if (resetCode.Status == 3)
                {
                    return new ResetPasswordResult
                    {
                        Success = false,
                        Message = "這組驗證碼已過期"
                    };
                }

                if (resetCode.Status == 4)
                {
                    return new ResetPasswordResult
                    {
                        Success = false,
                        Message = "這組驗證碼已失效，請重新申請"
                    };
                }

                if (resetCode.ExpiredAt < _clock.Now)
                {
                    _accountRepository.MarkPasswordResetCodeAsExpired(resetCode.Id);
                    return new ResetPasswordResult
                    {
                        Success = false,
                        Message = "驗證碼已超過 10 分鐘有效期，請重新申請"
                    };
                }

                var passwordHolder = new account { id = resetCode.UserId };
                var hashedPassword = PasswordHashHelper.HashPassword(passwordHolder, newPassword);

                _accountRepository.UpdatePasswordByUserId(resetCode.UserId, hashedPassword);
                AppAuthentication.ForgetCachedAuthState(_memoryCache, resetCode.UserId);   // 舊登入立刻失效，不等快取過期
                _accountRepository.MarkPasswordResetCodeAsVerified(resetCode.Id);
                _accountRepository.CancelActivePasswordResetCodes(resetCode.UserId, email);
                _memoryCache.Remove(attemptKey);

                return new ResetPasswordResult
                {
                    Success = true,
                    Message = "密碼已重設完成，請使用新密碼重新登入"
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "重設密碼時發生錯誤");
                return new ResetPasswordResult
                {
                    Success = false,
                    Message = "重設密碼時發生錯誤，請稍後再試或聯絡管理員。"
                };
            }
        }

        // 錯誤次數的快取鍵（見 ResetPassword 的說明）。
        // 帳號存在：以帳號 id 為單位。
        // 帳號不存在：以正規化後的 email 為單位。NFKC 會把全形字元轉成半形，再轉小寫，
        // 和資料庫「不分大小寫、不分全形半形」的比對方式盡量一致。
        // 不可以讓所有不存在的 email 共用一個計數：先用假 email 把共用計數用完，
        // 再用目標 email 試一次，回「次數過多」就代表帳號不存在，等於又能列舉帳號。
        public static string GetPasswordResetAttemptKey(int? userId, string? email = null)
        {
            if (userId.HasValue)
            {
                return $"password-reset-attempts:user:{userId.Value}";
            }

            var normalized = (email ?? string.Empty).Normalize(System.Text.NormalizationForm.FormKC).Trim().ToLowerInvariant();
            return $"password-reset-attempts:email:{normalized}";
        }

        public ApiDetailedOperationResponse UpdateAccount(account user)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(user.password))
                {
                    user.password = PasswordHashHelper.HashPassword(user, user.password);
                }

                _accountRepository.UpdateAccount(user);
                AppAuthentication.ForgetCachedAuthState(_memoryCache, user.id);             // 有改密碼時舊登入立刻失效
                return new ApiDetailedOperationResponse
                {
                    Success = true,
                    Message = "帳號更新成功"
                };
            }
            catch (SqlException sqlEx)
            {
                _logger.LogError(sqlEx, "更新帳號 {UserId} 時發生資料庫錯誤", user.id);
                return new ApiDetailedOperationResponse
                {
                    Success = false,
                    // 2627 / 2601 是 SQL Server 的唯一值重複錯誤，通常是帳號名稱或 email 已被使用。
                    Message = sqlEx.Number is 2627 or 2601
                        ? "帳號更新失敗：帳號名稱或電子郵箱已被使用。"
                        : "帳號更新失敗，請稍後再試。",
                    ErrorCode = sqlEx.Number
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "更新帳號 {UserId} 時發生錯誤", user.id);
                return new ApiDetailedOperationResponse
                {
                    Success = false,
                    // 不回傳 StackTrace，也不回傳例外原文；「找不到帳號」這類訊息是我們自己寫的，可以顯示。
                    Message = "帳號更新失敗：" + ApiExceptionTranslator.ToUserMessage(ex, "請稍後再試。")
                };
            }
        }

        public ApiOperationResponse ToggleAccountStatus(int id, bool isActive)
        {
            try
            {
                _accountRepository.ToggleAccountStatus(id, isActive);
                AppAuthentication.ForgetCachedAuthState(_memoryCache, id);                  // 停用後對方的登入立刻失效
                return new ApiOperationResponse
                {
                    Success = true,
                    Message = isActive ? "帳號已啟用" : "帳號已停用"
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "更新帳號 {UserId} 狀態時發生錯誤", id);
                return new ApiOperationResponse
                {
                    Success = false,
                    Message = "更新帳號狀態失敗，請稍後再試。"
                };
            }
        }

        // 建立帳號（前台註冊、後台新增共用）。回傳成功與否，以及可以直接顯示給使用者的中文訊息。
        // 帳號或 email 重複時告訴使用者是哪一項；其他非預期錯誤寫進 log，畫面只顯示「請稍後再試」，
        // 不把資料庫的原始錯誤訊息丟給使用者。
        public ApiOperationResponse CreateAccount(account user)
        {
            try
            {
                user.role = string.IsNullOrWhiteSpace(user.role) ? "user" : user.role;
                user.isActive = true;
                user.password = PasswordHashHelper.HashPassword(user, user.password);

                var result = _accountRepository.CreateAccount(user);
                return result switch
                {
                    CreateAccountResult.Created => new ApiOperationResponse { Success = true, Message = "新增帳號成功" },
                    CreateAccountResult.DuplicateUserName => new ApiOperationResponse { Success = false, Message = "這個帳號名稱已經有人使用，請換一個。" },
                    _ => new ApiOperationResponse { Success = false, Message = "這個電子郵件已經註冊過，請改用其他信箱，或到登入頁使用「忘記密碼」。" }
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "建立帳號 {UserName} 時發生錯誤", user.userName);
                return new ApiOperationResponse { Success = false, Message = "新增帳號失敗，請稍後再試。" };
            }
        }

        public PasswordResetEmailDiagnosticInfo GetPasswordResetEmailDiagnosticInfo()
        {
            var localSecretsPath = Path.Combine(_environment.ContentRootPath, "appsettings.LocalSecrets.json");
            var scriptPath = Path.Combine(
                _environment.ContentRootPath,
                _passwordResetEmailOptions.ScriptRelativePath.Replace('/', Path.DirectorySeparatorChar));

            return new PasswordResetEmailDiagnosticInfo
            {
                EnablePythonBridge = _passwordResetEmailOptions.EnablePythonBridge,
                FallbackToLogWhenUnavailable = _passwordResetEmailOptions.FallbackToLogWhenUnavailable,
                PythonExecutable = _passwordResetEmailOptions.PythonExecutable,
                ScriptRelativePath = _passwordResetEmailOptions.ScriptRelativePath,
                ScriptExists = File.Exists(scriptPath),
                LocalSecretsExists = File.Exists(localSecretsPath),
                SenderEmail = _passwordResetEmailOptions.SenderEmail,
                SenderPasswordLength = _passwordResetEmailOptions.SenderPassword?.Length ?? 0,
                SmtpHost = _passwordResetEmailOptions.SmtpHost,
                SmtpPort = _passwordResetEmailOptions.SmtpPort
            };
        }

        private static string GenerateSixDigitCode()
        {
            return RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        }

        private static AccountLoginResult InvalidLogin()
        {
            return new AccountLoginResult
            {
                Success = false,
                ErrorMessage = "帳號或密碼錯誤"
            };
        }
    }
}
