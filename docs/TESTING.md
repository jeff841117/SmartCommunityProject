# 測試說明

這份文件整理目前專案的測試現況，以及面試時應該怎麼誠實描述。

## 1. 目前實際狀況

截至目前為止：

- 已有 `xUnit` 整合測試專案 `tests/SmartCommunity.Tests`，涵蓋預約與排隊的並行規則（見下方 1-1）
- `.github/workflows` 目前沒有 CI 測試流程
- 專案目錄中存在多份 smoke test log

例如：

- `src/SmartCommunity.Web/account_layer_smoketest.log`
- `src/SmartCommunity.Web/login_layer_smoketest.log`
- `src/SmartCommunity.Web/observer_smoketest.log`
- `src/SmartCommunity.Web/future-planning-smoke-stdout.log`

## 1-1. 自動化整合測試（tests/SmartCommunity.Tests）

驗證預約與排隊在「同時操作」時不會超賣、不會重複補位，以及帳號查詢不會反覆修改資料表結構。

> ⚠️ 這些測試會**清空預約與排隊資料表**，只能連到名稱以 `_tests` 結尾的專用測試資料庫。
> 連到其他資料庫（例如真實資料所在的 `sql_db_test`）時，測試會直接拒絕執行。

第一次使用先建立測試資料庫（從 `sql_db_test` 複製 schema，COPY_ONLY 備份不影響原資料庫）：

```powershell
# 以 sql_db_test 的 COPY_ONLY 備份還原成 sql_db_phase1_tests，檔案放在專案根目錄的 .testdb（不進版控）
powershell -ExecutionPolicy Bypass -File tests\setup-test-database.ps1
```

執行測試：

```powershell
dotnet test tests/SmartCommunity.Tests
```

要改連其他測試資料庫時，設定環境變數 `SQL_TEST_CONNECTION`。

目前的測試：
| 測試 | 驗證內容 |
|---|---|
| 二十人同時搶一個名額 | 只有 1 人開始使用，其餘 19 人排隊且順位不重複 |
| 同一人連點十次 | 最多只留下 1 筆紀錄 |
| 同時觸發十次補位 | 空出 1 個名額只會補上 1 人 |
| 查詢帳號多次 | 不會對 member 表執行 ALTER TABLE |

網站本身也可以改連測試資料庫做手動驗證（不動到真實資料）：

```powershell
$env:ConnectionStrings__Default = "Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=sql_db_phase1_tests;Integrated Security=True;Encrypt=False;TrustServerCertificate=True;"
dotnet run --project src/SmartCommunity.Web
```

## 2. 代表什麼意思

這表示專案的核心並行規則已有自動化整合測試保護，其餘功能（登入、權限、API）目前仍以手動與冒煙測試為主。

簡單講：

- 預約與排隊的並行規則：有自動化測試
- 其他功能：有測過，但還沒形成完整的自動化測試架構

## 3. 目前最適合的測試分類

### 手動功能測試

可直接測：

- 登入
- 忘記密碼
- 立即預約
- 未來預約
- 排隊
- 管理者取消 / 強制結束
- Swagger API

### 啟動與整體 Smoke Test

可透過：

- `dotnet build`
- `dotnet run`
- 頁面點測
- Swagger 點測

確認系統至少可啟動、主要路由可進入。

## 4. 建議最小驗證流程

### 啟動驗證

```powershell
cd src/SmartCommunity.Web
dotnet build
dotnet run
```

### 頁面驗證

至少確認：

1. 登入頁可開
2. 設備頁可開
3. 我的預約頁可開
4. 管理頁可開
5. Swagger 可開

### 流程驗證

至少驗證：

1. 一般會員可登入
2. 管理者可登入
3. 立即預約成功
4. 滿位後可進排隊
5. 取消後順位會更新
6. 忘記密碼流程可觸發

## 5. 面試時怎麼誠實講

建議說法：

預約與排隊最容易出錯的地方是「同時操作」，所以我先補了 xUnit 整合測試，直接對獨立的測試資料庫發出並行請求：例如 20 人同時搶 1 個名額，修正前會有 18 人同時開始使用，加上設備鎖之後只會有 1 人。登入、權限與 API 層目前仍以手動與 smoke test 驗證為主，下一步會補上這些部分的自動化測試與 CI。

## 6. 下一步最值得補的測試

### 單元測試

優先補：

- `ReservationService`
- `QueueService`
- `CurrentUserService`

### 整合測試

優先補：

- API endpoint
- Session 權限
- Reservation / WaitingQueue 資料流

### 部署前檢查

可補：

- build 檢查
- 啟動檢查
- Swagger 健康檢查

## 7. 這份文件的重點

你不需要把專案說成「已經有完整測試」。  
更好的說法是：

- 目前有基本驗證痕跡
- 但沒有完整自動化測試
- 你知道下一步該怎麼補
