# 第 3 階段：模組化交接包

這份文件是第 3 階段開工前的交接包：說明要搬成什麼樣子、哪些東西不能動、分幾批做、每批怎樣才算完成。
實作時照這份文件推進；做法有變動時，先改這份文件再改程式。

## 一、目標

把目前單一專案 `sql/` 裡「Controllers / Models / Repositories / Services 各放一堆」的結構，
搬成依「業務模組」分開的模組化單體（Modular Monolith），讓之後加公告、住戶、快遞、帳單等新模組時，
不用改動既有模組。

**行為完全不變**：這一階段只搬家、不改功能。頁面、API、資料庫、設定檔、部署方式對使用者都一樣。

## 二、不能動的東西（硬性限制）

| 項目 | 規則 | 原因 |
|---|---|---|
| 資料庫 | 不新增 migration、不改任何表 | 這階段只搬程式 |
| migration 腳本名稱 | 必須維持 `sql.Database.Migrations.000X_xxx.sql` | DbUp 用這個名稱判斷腳本跑過沒；名稱一變，正式資料庫會把所有腳本當新的重跑 |
| 網站組件名稱 | 網站專案輸出仍是 `sql.dll`（`AssemblyName` 固定為 `sql`） | 正式站用 `pm2` 執行 `dotnet sql.dll`，改名就要動正式站的啟動設定 |
| 網址 | 所有頁面與 API 路徑不變 | 前端、書籤、Swagger 展示都依賴它 |
| 設定 | `appsettings*.json` 的鍵、`appsettings.LocalSecrets.json` 的讀取位置不變 | 正式站的機密設定不在 repo 裡，不能讓它讀不到 |
| 認證 Cookie / DataProtection | 名稱與金鑰位置不變 | 一變，所有已登入的人都會被登出 |
| migration 執行位置 | `DatabaseMigrator` 與 `Database/Migrations/*.sql` 必須在同一個組件（目前是 Web）；要搬就一起搬，`LogicalName` 也跟著搬 | `DatabaseMigrator` 用 `Assembly.GetExecutingAssembly()` 找腳本；分開後會找不到任何腳本，DbUp 不報錯、只是什麼都不跑 |
| 測試 | 既有測試不刪、不放寬；只調整 `using` 與專案參照 | 測試是這階段「行為不變」的唯一證據 |

## 三、目標結構

```
SmartCommunity.sln                       （由 sql.sln 改名）
src/
  SmartCommunity.Web/                    網站入口：Program.cs、Controllers、Views、wwwroot、appsettings
                                         （AssemblyName = sql，輸出仍是 sql.dll）
  SmartCommunity.SharedKernel/           各模組共用：台灣時鐘、資料庫連線、API 回應格式、業務例外、稽核紀錄
  Modules/
    SmartCommunity.Identity/             帳號、登入、忘記密碼
    SmartCommunity.Reservations/         設備、預約、排隊、觀察者、背景到期檢查（複數，見 3-4 備註）
tests/
  SmartCommunity.Tests/                  （由 tests/sql.Tests 改名）
```

模組之間的規則：

- `Web` 可以參照所有模組；模組只能參照 `SharedKernel`，**模組之間不互相參照**。
- 模組需要別的模組的資料時，透過 `SharedKernel` 裡的介面（目前預約模組只需要「目前登入者」，已經由 `CurrentUser` 傳入，不需要參照 Identity）。
- Controllers 與 Views 留在 `Web`：頁面與 API 是同一個網站的入口，拆到模組裡對作品集沒有額外價值，反而要處理 Razor 跨組件載入。
- 每個模組提供一個 `AddXxxModule(this IServiceCollection)` 擴充方法，`Program.cs` 只呼叫它，不再逐一註冊模組內部的類別。
- 命名空間跟著專案改成 `SmartCommunity.*`（例如 `sql.Services.TaiwanClock` → `SmartCommunity.SharedKernel.Time.TaiwanClock`）。

`Notification`、`Announcement`、`Parcel`、`Billing` 不在這一階段建立：Notification 會在第 5 階段接 SignalR 時建立，其他在第 4 階段新模組時建立。

## 四、分批

每一批都照同一套流程：特性測試或新測試 → 實作 → 測試連跑 3 次 → 煙霧測試 → 送審查 session → 修正 → 提交推送 reserve-refactor → CI 綠燈 → 用 git patch 同步到正式專案 reserve（含檔案搬移）→ 提交推送。不部署。

同步到正式專案時注意：git patch 只會搬「有被 git 追蹤」的檔案。被忽略或未追蹤的檔案（`appsettings.LocalSecrets.json`、`.config/`、`*.pubxml.user` 等）會留在舊資料夾，
套用 patch 後要手動搬到新位置，確認舊資料夾只剩執行紀錄等可丟棄的檔案後再刪除。

### 3-1 搬家與鎖定名稱

- 為 migration 嵌入資源指定固定的 `LogicalName`（`sql.Database.Migrations.%(Filename)%(Extension)`），之後怎麼搬都不會變。
- 新增測試：列出網站組件裡的 migration 資源名稱，必須和 `0001`～`0005` 的既有名稱完全相同。
- `sql/` → `src/SmartCommunity.Web/`、`sql.sln` → `SmartCommunity.sln`、`tests/sql.Tests` → `tests/SmartCommunity.Tests`（用 `git mv` 保留歷史）。
- `AssemblyName` 固定為 `sql`、`RootNamespace` 暫時維持 `sql`（命名空間在後面幾批跟著搬移一起改）。
- 更新 CI、`docs/DEPLOYMENT.md`、`docs/SETUP.md`、`docs/TESTING.md`、README 裡的路徑。

**完成標準**

1. 發佈輸出仍有 `sql.dll`，且 `dotnet sql.dll` 可以啟動。
2. migration 資源名稱測試通過；用已有 SchemaVersions 的測試資料庫啟動網站，不會重跑任何腳本。
3. 既有測試全部通過，CI 綠燈。
4. 煙霧測試：頁面、登入、預約、排隊、結束使用後補位都正常。

### 3-2 SharedKernel

搬入：`TaiwanClock`、`DBmanager`、`ApiOperationResponse` 與 `ApiResponseFactory`、`BusinessRuleException`、`ApiExceptionTranslator`、稽核紀錄（`AdminActionLog*` 的 Model / Repository / Service）。

另外把 `CurrentUser`（目前登入者的純資料類別）與角色規則 `UserRoles` 搬進 SharedKernel：預約模組要用它，又不能參照 Web 或 Identity。
依賴 HttpContext 的 `CurrentUserService` 留在 Web。

稽核紀錄的取捨：`AdminActionType` 列舉含預約專用的操作類型，仍放在 SharedKernel，當作全站共用的稽核目錄
（若獨立成模組，預約模組就得參照它，違反「模組不互相參照」）。代價是新模組要寫稽核時得改 SharedKernel 的列舉與顯示文字；
第 4 階段模組變多時，可改成「操作類型只是整數，各模組自訂數值區段（例如預約 1～99、快遞 100～199）並註冊自己的顯示名稱」。

**完成標準**：`SharedKernel` 不參照任何模組或 `Web`；既有測試全部通過；煙霧測試正常。

### 3-3 Identity 模組

搬入：`account`、帳號相關 Model、`AccountRepository`、`AccountService`、忘記密碼（`PasswordReset*`、寄信橋接與佇列）、`PasswordHashHelper`。
模組會用到 `IWebHostEnvironment`、`IMemoryCache` 等 ASP.NET Core 型別，模組專案要加 `<FrameworkReference Include="Microsoft.AspNetCore.App" />`。
`AppAuthentication`、`CurrentUserService` 依賴 HttpContext，留在 `Web`。

實作備註：
- `AccountService` 清除登入快取原本呼叫 Web 的 `AppAuthentication`，改為 Identity 的 `AuthStateCache`（快取鍵字串不變），Web 轉呼叫它。
- 模組改用 `IHostEnvironment`（只需要 ContentRootPath 與環境名稱），不綁定網站主機。
- `AccountManagementOptions`、`AccountDisplayHelper` 偏畫面用途（下拉選單、中文顯示），因帳號查詢會用到先放在 Identity；
  之後若 Identity 要給其他介面（例如 App）使用，顯示文字再拆回 Web。

**完成標準**：Identity 只參照 `SharedKernel`；登入、註冊、忘記密碼流程的測試全部通過；煙霧測試含登入。

### 3-4 Reservation 模組

搬入：設備、預約、排隊的 Model / Repository / Service，`EquipmentLock`、`RepositorySqlHelper`、觀察者（Subject / Manager / Observer）、`EquipmentStateNotifier`、`QueueProcessingCoordinator`、`FutureReservationPlanningService`、`ExpiredReservationCheckerService`。

實作備註：
- 專案與命名空間用複數 `SmartCommunity.Reservations`：模組裡有 `Reservation` 類別，若命名空間也叫 `SmartCommunity.Reservation`，
  3-5 把網站改成 `SmartCommunity.Web.*` 之後，網站程式寫 `Reservation` 會先找到同名命名空間而編譯失敗。
- `AdminRescheduleReservationFormViewModel` 同時是 API 請求格式與服務層輸入，搬進模組（類別名稱不變，Swagger schema 不變）。
- 驗證多做一項：比對搬移前後的 `swagger.json`，必須逐字相同。
- `ReservationDashboardFilterOptions` 是後台儀表板的下拉選單選項，和篩選條件同檔一起搬進模組（與 3-3 的 `AccountManagementOptions` 同一類取捨）；
  模組要給其他介面使用時再拆回 Web。

**完成標準**：Reservations 只參照 `SharedKernel`；並行測試（20 個請求搶 1 個名額只成功 1 筆）與所有預約排隊測試通過；煙霧測試完整跑一次。

### 3-5 收尾

- `Web` 剩下的命名空間改成 `SmartCommunity.Web.*`，`Program.cs` 改成呼叫各模組的 `AddXxxModule`。
- 新增架構測試：用反射檢查「模組不參照其他模組、SharedKernel 不參照任何模組」。
- 更新 `docs/ARCHITECTURE.md` 與 README 的結構圖。

實作備註：
- 新增 `ModuleRegistrationTests`：啟動真正的網站主機，確認每個模組的服務取得到、生命週期（每個請求一份 / 單例）與兩個背景服務的順序都和以前一樣。
- 寫這個測試時發現既有問題：`appsettings.LocalSecrets.json` 原本用 `AddJsonFile` 加在設定來源最後，會蓋過環境變數與測試設定，
  所以用環境變數關掉寄信（`PasswordResetEmail__EnablePythonBridge=false`）其實關不掉。
  已改成插在 `appsettings*.json` 之後、環境變數之前（和 ASP.NET Core user secrets 相同位置），並加測試固定這個順序。

**完成標準**：架構測試通過；文件裡的結構和實際資料夾一致；既有測試全部通過。

## 五、這一階段的驗收總表

- [x] 既有測試全部通過（3-5 完成時共 101 個），CI 綠燈。
- [x] 發佈輸出仍是 `sql.dll`，正式站部署時不用改 pm2 設定。
- [x] 正式資料庫啟動時不會重跑任何 migration（資源名稱以 LogicalName 固定，有測試保護）。
- [x] 網址、設定鍵、登入狀態都不受影響（swagger.json 搬移前後逐字相同）。
- [x] 架構測試保證模組邊界（反射與 csproj 兩層檢查）。

## 六、部署注意（給之後真的要部署時）

- 發佈指令的專案路徑從 `sql/sql.csproj` 改成 `src/SmartCommunity.Web/SmartCommunity.Web.csproj`，輸出目錄與 `sql.dll` 不變。
- 部署前先用正式資料庫的備份還原到 `_tests` 資料庫，以新版本啟動一次，確認 SchemaVersions 筆數沒有增加。
- 命名空間改成 `SmartCommunity.*` 後，log 分類名稱會跟著變；之後若在 appsettings 依分類設定 log 等級，要用新名稱。
- 設定載入順序改了：`appsettings.LocalSecrets.json` 現在會被環境變數覆蓋（以前是它蓋過環境變數）。
  部署前確認正式站 pm2 沒有設定和 LocalSecrets 同名、但值不同的環境變數（例如 `PasswordResetEmail__*`、`ConnectionStrings__Default`），否則部署後會改用環境變數的值。
- 本機開發用 `dotnet run` 時，執行目錄變了會產生新的 DataProtection 金鑰，本機瀏覽器要重新登入一次；正式站執行目錄不變，不受影響。
