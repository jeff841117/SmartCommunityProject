using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using sql.Models;
using sql.Repositories;
using sql.Services;

//建立 ASP.NET Core 應用程式的 builder，並指定執行目錄與靜態檔目錄
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = "wwwroot"
});

// 清除預設日誌輸出，改為使用 Console 與 Debug 兩種 logging provider
builder.Logging.ClearProviders(); //清掉系統原本預設的日誌提供者
builder.Logging.AddConsole();     //讓 log 輸出到終端機 / 主控台
builder.Logging.AddDebug();       //讓 log 輸出到 Visual Studio 的 Debug 視窗

// 本機私密設定檔不進 Git。Gmail、資料庫或其他敏感設定優先放這裡，避免直接寫進版本庫。
// 載入本機敏感設定檔，若檔案不存在則略過，內容變更時自動重新載入
builder.Configuration.AddJsonFile("appsettings.LocalSecrets.json", optional: true, reloadOnChange: true);  //optional: true 檔案不存在也不會報錯  reloadOnChange: true 檔案內容改變時，組態可以重新載入

// ASP.NET Core DataProtection 預設會把金鑰寫到使用者目錄。
// 這台環境對預設路徑沒有權限，因此改存到專案可控資料夾，避免 Session / Cookie 啟動失敗。 建立 Data Protection 金鑰存放路徑，並確保資料夾存在
var dataProtectionKeyDirectory = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "DataProtectionKeys");  //用 Path.Combine(...) 組出路徑  根目錄 builder.Environment.ContentRootPath  子資料夾 App_Data/DataProtectionKeys
Directory.CreateDirectory(dataProtectionKeyDirectory);    // 資料夾不存在就建立 已存在則不會報錯

// 這裡是 ASP.NET Core 的服務註冊區。
// 可以把它想成先把系統會用到的工具準備好，之後 Controller / Service 需要時框架會自動注入。
builder.Services.AddControllersWithViews();                                     //註冊 MVC 功能，讓專案可以使用 Controller 搭配 Razor View
builder.Services.AddDataProtection()                                            //啟用 ASP.NET Core 的資料保護機制
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeyDirectory));    //把加密金鑰實際存到指定資料夾，而不是每次重啟都重新產生
builder.Services.AddEndpointsApiExplorer();                                     //讓系統能探索 API 端點資訊，常用於 Swagger 產生文件
builder.Services.AddSwaggerGen(options =>                                       //啟用 Swagger 產生器
{
    options.SwaggerDoc("v1", new()                                              //定義一份名稱為 v1 的 API 文件 
    {
        Title = "Smart Community Reservation API",                              //設定文件標題、版本、描述
        Version = "v1",
        Description = "作品集版本的預約、排隊、帳號與管理後台 API。"
    });
});
builder.Services.Configure<PasswordResetEmailOptions>(                          //從設定檔抓 PasswordResetEmail 區段 綁定到 PasswordResetEmailOptions
    builder.Configuration.GetSection("PasswordResetEmail"));                    //將密碼重設信設定綁定到 PasswordResetEmailOptions

// 讓 Service 也能讀到目前這次請求的 HttpContext。
builder.Services.AddHttpContextAccessor();

// 記憶體快取：目前用來記錄忘記密碼驗證碼的錯誤次數（見 AccountService）。
builder.Services.AddMemoryCache();

// 限流：登入與忘記密碼這類「可以被暴力嘗試」的端點，同一個來源 IP 每分鐘最多 10 次。
// 端點上標記 [EnableRateLimiting(RateLimitPolicies.Auth)] 才會套用，其他頁面不受影響。
// 要調整次數或時間窗，改下面的 PermitLimit / Window 即可。
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(RateLimitPolicies.Auth, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: RateLimitPolicies.GetClientIp(httpContext),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // 超過次數時回 429，並依請求型態給中文訊息。
    options.OnRejected = async (context, cancellationToken) =>
    {
        var response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (context.HttpContext.Request.Path.StartsWithSegments("/api"))
        {
            response.ContentType = "application/json; charset=utf-8";
            await response.WriteAsync("{\"success\":false,\"message\":\"嘗試次數過多，請稍後再試。\"}", cancellationToken);
        }
        else
        {
            response.ContentType = "text/plain; charset=utf-8";
            await response.WriteAsync("嘗試次數過多，請稍後再試。", cancellationToken);
        }
    };
});

// 舊資料存取核心目前先保留，避免一次改太多造成風險。
builder.Services.AddScoped<DBmanager>();

// Repository 是新加的資料層邊界。 註冊各資料存取 Repository，使用 Scoped 生命週期供每次請求共用
builder.Services.AddScoped<EquipmentRepository>();              //設備
builder.Services.AddScoped<AccountRepository>();                //帳號
builder.Services.AddScoped<AdminActionLogRepository>();         //管理操作紀錄
builder.Services.AddScoped<ReservationRepository>();            //預約
builder.Services.AddScoped<QueueRepository>();                  //排隊

// 目前登入者資訊統一由這個 Service 整理。 註冊目前使用者、設備通知、排隊協調與密碼重設寄信等業務服務
builder.Services.AddScoped<CurrentUserService>();               //取得目前登入者資訊
// 台灣時間來源：TimeProvider 是 .NET 內建的時間抽象，TaiwanClock 負責換算成台灣時間（見 Services/TaiwanClock.cs）。
// 兩者都是單例；測試時可以換成假的 TimeProvider 來指定「現在」。
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TaiwanClock>();
builder.Services.AddScoped<EquipmentStateNotifier>();           //通知設備狀態變化
builder.Services.AddScoped<QueueProcessingCoordinator>();       //協調排隊流程或排隊邏輯
builder.Services.AddScoped<PasswordResetEmailBridge>();         //串接密碼重設寄信流程

// Service 層負責業務流程，Repository 層負責資料存取。  註冊各功能的業務服務，集中處理設備、帳號、預約、排隊與規劃等商業邏輯
builder.Services.AddScoped<EquipmentService>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<AdminActionLogService>();
builder.Services.AddScoped<ReservationService>();
builder.Services.AddScoped<QueueService>();
builder.Services.AddScoped<FutureReservationPlanningService>();

// 背景服務：固定時間檢查是否有過期預約需要自動結束。 
builder.Services.AddHostedService<ExpiredReservationCheckerService>();
// 忘記密碼寄信改在背景處理（見 PasswordResetEmailQueue 的說明）。佇列整個網站共用一份，所以是 Singleton。
// 全域例外處理：API / AJAX 請求發生未處理的例外時，回傳統一格式的 JSON，不外洩例外原文（見 GlobalExceptionHandler）。
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddSingleton<PasswordResetEmailQueue>();
builder.Services.AddHostedService<PasswordResetEmailWorker>();

if (!builder.Environment.IsDevelopment())                           //判斷目前不是開發環境
{
    // 正式環境不要直接把太細的驗證錯誤(關閉預設的模型驗證錯誤自動回應)暴露給使用者。 
    builder.Services.Configure<ApiBehaviorOptions>(options =>       //設定 API 的行為選項
    {
        options.SuppressModelStateInvalidFilter = true;             //關掉預設的 ModelState 驗證失敗自動回應
    });
}

// 登入狀態改用 Cookie 認證（取代原本的 Session），權限用 [Authorize] Policy 宣告（見 Services/AppAuthentication.cs）。
builder.Services.AddAppAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddAppCsrfProtection(builder.Configuration, builder.Environment);   // CSRF 防護（見 Services/CsrfProtection.cs）

// 正式站是「瀏覽器 --https--> Cloudflare --> cloudflared --http--> 本機網站」，網站本身收到的是 http。
// cloudflared 會帶 X-Forwarded-Proto: https，這裡讓網站採信它，把請求視為 https，原因：
// 1. 防偽 Cookie 設成一律 Secure，若網站以為是 http 會直接丟例外，有表單的頁面全部 500。
// 2. 未登入導向登入頁、HSTS、UseHttpsRedirection 都依 Request.IsHttps 判斷。
// 只採信 X-Forwarded-Proto；來源 IP 仍由限流政策讀 CF-Connecting-IP（見 Services/RateLimitPolicies.cs）。
// 預設只信任本機（127.0.0.1 / ::1）送來的標頭，也就是同一台機器上的 cloudflared，外部偽造的標頭不會被採用。
// 之後若 Proxy 不在本機（例如另一台主機或容器），要在 KnownProxies / KnownNetworks 加上它的位址。
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
});

// 只要 Cookie 是「一律 Secure」（非開發環境、且沒有用 Authentication:CookieSecure=false 開本機 http 測試模式），
// 就把 http 請求轉到 https 的 443 埠。原因：
// - 使用者用 http:// 進站時 Cloudflare 會帶 X-Forwarded-Proto: http，防偽系統看到 http 會丟例外變成 500。
// - 網站本身只監聽 http，UseHttpsRedirection 找不到 https 埠就不會轉址，所以要明確指定 443（Cloudflare 對外的 https 埠）。
// 判斷條件和 Services/AppAuthentication.cs、Services/CsrfProtection.cs 的 Secure 設定一致，之後若要改要三處一起改。
if (!builder.Environment.IsDevelopment() && builder.Configuration.GetValue("Authentication:CookieSecure", true))
{
    builder.Services.AddHttpsRedirection(options => options.HttpsPort = 443);
}

var app = builder.Build();                                          // 根據前面註冊的服務與設定建立 WebApplication 實例

// 啟動時先把資料庫結構更新到最新版（見 Database/DatabaseMigrator.cs）。
// 已執行過的腳本不會重跑；結構更新失敗會直接中止啟動，避免帶著錯誤的資料庫結構對外服務。
// 若之後改成由部署流程另外執行 migration，可在設定檔把 Database:RunMigrationsOnStartup 設成 false。
if (app.Configuration.GetValue("Database:RunMigrationsOnStartup", true))
{
    var migrationLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseMigration");
    sql.Database.DatabaseMigrator.Migrate(new DBmanager(app.Configuration).ConnectionString, migrationLogger);
}

// 必須放在最前面：後面的 HSTS、HTTPS 導向、認證、防偽都要看到「已還原成 https」的請求。
app.UseForwardedHeaders();

// 設定請求處理管線。 非開發環境啟用統一錯誤頁與 HSTS，避免暴露詳細錯誤並強制使用 HTTPS
if (!app.Environment.IsDevelopment())                               //判斷目前不是開發環境
{
    app.UseHsts();                                                  //啟用 HTTP Strict Transport Security
}

// 全域例外處理（所有環境都啟用，取代原本手寫的 try/catch 中介軟體）：
// - API / AJAX 請求：由 GlobalExceptionHandler 回傳統一 JSON；業務規則錯誤回 400 + 原訊息，其他回 500 + 通用訊息。
// - 一般頁面：導到 /Home/Error 中文錯誤頁。
// 舊的手寫中介軟體把所有例外都回 500「系統發生錯誤」，連「設備不存在」這種使用者可以理解的錯誤也看不到，所以移除。
app.UseExceptionHandler("/Home/Error");

//  .NET 內建的流水線關卡（通常順序不能排錯）
app.UseHttpsRedirection();  // 強制走 HTTPS
app.UseStaticFiles();       // 讓網站可以直接提供 wwwroot 內的 CSS、JS、圖片等靜態檔
app.UseRouting();           // 啟用路由解析
app.UseRateLimiter();       // 限流必須放在 UseRouting 之後，才讀得到端點上的 [EnableRateLimiting]
app.UseAuthentication();    // 讀取認證 Cookie，還原目前登入者（必須在 UseAuthorization 之前）
app.UseAuthorization();     // 檢查你能不能進來 (權限檢查)

app.UseSwagger();           //產生 Swagger JSON 文件
app.UseSwaggerUI(options => 
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "Smart Community Reservation API v1");  //啟用 Swagger 網頁介面
    options.RoutePrefix = "swagger";  //文件網址會對應到 /swagger
    // CSRF 防護要求 /api 的 POST 帶 X-Requested-With 標頭；讓 Swagger 頁面送出的請求自動加上，展示時不用手動填。
    options.UseRequestInterceptor("(request) => { request.headers['X-Requested-With'] = 'XMLHttpRequest'; return request; }");
});

app.MapControllers();       //讓標記式路由的 API Controller 生效

app.MapControllerRoute(     
    name: "default",        //設定 MVC 傳統路由
    pattern: "{controller=Account}/{action=Login}/{id?}");  //預設進入 AccountController 的 Login

app.Run();                  //啟動應用程式，開始接收請求

// 讓整合測試（WebApplicationFactory<Program>）可以從測試專案啟動整個網站。
public partial class Program { }
