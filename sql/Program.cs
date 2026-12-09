using Microsoft.AspNetCore.DataProtection;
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

// 啟用 Session，設定閒置 30 分鐘過期，並限制 Session Cookie 僅供伺服器端存取。  目前登入者的臨時身分卡。
builder.Services.AddSession(options =>                              //註冊 Session 服務
{
    options.IdleTimeout = TimeSpan.FromMinutes(30);                 //使用者如果 30 分鐘沒有操作，Session 就會過期
    options.Cookie.HttpOnly = true;                                 //前端 JavaScript 不能直接讀取這個 Cookie
    options.Cookie.IsEssential = true;                              //標記為必要 Cookie，即使使用者未同意非必要 Cookie，也可使用
});

var app = builder.Build();                                          // 根據前面註冊的服務與設定建立 WebApplication 實例

// 啟動時先把資料庫結構更新到最新版（見 Database/DatabaseMigrator.cs）。
// 已執行過的腳本不會重跑；結構更新失敗會直接中止啟動，避免帶著錯誤的資料庫結構對外服務。
// 若之後改成由部署流程另外執行 migration，可在設定檔把 Database:RunMigrationsOnStartup 設成 false。
if (app.Configuration.GetValue("Database:RunMigrationsOnStartup", true))
{
    var migrationLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseMigration");
    sql.Database.DatabaseMigrator.Migrate(new DBmanager(app.Configuration).ConnectionString, migrationLogger);
}

// 設定請求處理管線。 非開發環境啟用統一錯誤頁與 HSTS，避免暴露詳細錯誤並強制使用 HTTPS
if (!app.Environment.IsDevelopment())                               //判斷目前不是開發環境
{
    app.UseExceptionHandler("/Home/Error");                         //發生未處理錯誤時，轉到 /Home/Error
    app.UseHsts();                                                  //啟用 HTTP Strict Transport Security
}

// 全域例外處理：避免錯誤直接炸到使用者畫面上。 全域攔截未處理例外，記錄錯誤後依請求型態回傳 JSON 或導向錯誤頁
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "發生未處理的異常");

        if (context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            context.Response.StatusCode = 500;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"success\":false,\"message\":\"系統發生錯誤\"}");
        }
        else
        {
            context.Response.Redirect("/Home/Error");
        }
    }
});
//  .NET 內建的流水線關卡（通常順序不能排錯）
app.UseHttpsRedirection();  // 強制走 HTTPS
app.UseStaticFiles();       // 讓網站可以直接提供 wwwroot 內的 CSS、JS、圖片等靜態檔
app.UseRouting();           // 啟用路由解析
app.UseRateLimiter();       // 限流必須放在 UseRouting 之後，才讀得到端點上的 [EnableRateLimiting]
app.UseAuthorization();     // 檢查你能不能進來 (權限檢查)
app.UseSession();           // 啟用 Session，讓後續程式可以讀寫 HttpContext.Session

app.UseSwagger();           //產生 Swagger JSON 文件
app.UseSwaggerUI(options => 
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "Smart Community Reservation API v1");  //啟用 Swagger 網頁介面
    options.RoutePrefix = "swagger";  //文件網址會對應到 /swagger
});

app.MapControllers();       //讓標記式路由的 API Controller 生效

app.MapControllerRoute(     
    name: "default",        //設定 MVC 傳統路由
    pattern: "{controller=Account}/{action=Login}/{id?}");  //預設進入 AccountController 的 Login

app.Run();                  //啟動應用程式，開始接收請求
