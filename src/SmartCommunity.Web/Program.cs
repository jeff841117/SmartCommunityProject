using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration.Json;
using System.Threading.RateLimiting;
using SmartCommunity.Web.Models;
using SmartCommunity.Web.Services;
using SmartCommunity.SharedKernel;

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
// 檔案不存在就略過；內容變更時自動重新載入。
//
// 載入順序（後面的蓋前面的）：appsettings.json → appsettings.{環境}.json → LocalSecrets → 環境變數 → 命令列。
// 為什麼不直接 AddJsonFile 加在最後：那樣 LocalSecrets 會蓋過環境變數與測試設定，
// 例如測試或煙霧驗證用環境變數關掉寄信（PasswordResetEmail__EnablePythonBridge=false）也關不掉，會真的寄信。
// 所以把它插在最後一個 appsettings*.json 之後，讓環境變數、命令列、測試設定都能覆蓋它（和 ASP.NET Core 的 user secrets 同樣位置）。
var localSecretsSource = new JsonConfigurationSource
{
    Path = "appsettings.LocalSecrets.json",
    Optional = true,
    ReloadOnChange = true,
    FileProvider = builder.Configuration.GetFileProvider()
};
var configurationSources = builder.Configuration.Sources;
var lastAppSettingsIndex = configurationSources
    .Select((source, index) => (source, index))
    .Where(x => x.source is JsonConfigurationSource json && json.Path != null && json.Path.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
    .Select(x => x.index)
    .DefaultIfEmpty(configurationSources.Count - 1)
    .Max();
configurationSources.Insert(lastAppSettingsIndex + 1, localSecretsSource);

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

// 各模組的服務註冊（模組化單體：每個模組自己負責註冊自己的類別，見 docs/PHASE3_MODULARIZATION_PLAN.md）。
// 要新增模組時：在模組專案寫一個 AddXxxModule 擴充方法，然後在這裡多呼叫一行。
builder.Services.AddSharedKernel();                                 // 台灣時鐘、資料庫連線、稽核紀錄
builder.Services.AddReservationsModule();                           // 設備、預約、排隊、背景到期檢查
builder.Services.AddIdentityModule(builder.Configuration);          // 帳號、登入驗證、忘記密碼（含背景寄信）、住戶／房號
builder.Services.AddAnnouncementsModule();                          // 社區公告（依住戶棟別篩選，透過 IHouseholdDirectory）
builder.Services.AddParcelsModule();                                // 快遞代收（同一戶成員共用清單，透過 IHouseholdDirectory）
builder.Services.AddBillingModule();                                // 社區帳單（批次產生用啟用中戶別，透過 IHouseholdDirectory）

// 網站自己的服務：目前登入者（從認證 Cookie 讀出，依賴 HttpContext，所以留在網站）。
builder.Services.AddScoped<CurrentUserService>();
// 側邊欄數字徽章（我的快遞待領取、我的帳單未繳）：每個請求一份，同一請求只查一次。
builder.Services.AddScoped<PortalBadgeService>();
// 全域例外處理：API / AJAX 請求發生未處理的例外時，回傳統一格式的 JSON，不外洩例外原文（見 GlobalExceptionHandler）。
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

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
    SmartCommunity.Web.Database.DatabaseMigrator.Migrate(new DBmanager(app.Configuration).ConnectionString, migrationLogger);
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
