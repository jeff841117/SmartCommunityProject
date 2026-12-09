# 測試說明

本文件說明作品集版本目前建議的最小驗證流程。

## 1. 基本建置

```powershell
cd src/SmartCommunity.Web
dotnet build
```

預期結果：
- Build 成功
- 無新增 error

## 1-1. 自動化整合測試（tests/SmartCommunity.Tests）

驗證預約與排隊在「同時操作」時不會超賣、不會重複補位，忘記密碼不會洩漏帳號是否存在，以及資料庫 migration 可以從空資料庫建出完整結構。

> ⚠️ 這些測試會**清空預約與排隊資料表**，只能連到名稱以 `_tests` 結尾的專用測試資料庫。
> 連到其他資料庫（例如真實資料所在的 `sql_db_test`）時，測試會直接拒絕執行。

只需要安裝 .NET 10 SDK 與 SQL Server LocalDB，直接執行：

```powershell
dotnet test tests/SmartCommunity.Tests
```

第一次執行時會自動建立 LocalDB 資料庫 `sql_db_migration_tests`，並用網站同一套 migration 腳本（`src/SmartCommunity.Web/Database/Migrations`）建出結構，不需要任何正式資料庫的備份。
要改連其他測試資料庫時，設定環境變數 `SQL_TEST_CONNECTION`（資料庫名稱一樣必須以 `_tests` 結尾）。
另外，「從空資料庫執行 migration」測試每次會刪除並重建 `sql_db_fresh_migration_tests`，用來確認真的能從零建出結構；兩個資料庫都只在本機 LocalDB。

目前的測試：
| 測試 | 驗證內容 |
|---|---|
| 二十人同時搶一個名額 | 只有 1 人開始使用，其餘 19 人排隊且順位不重複 |
| 同一人連點十次 | 最多只留下 1 筆紀錄 |
| 同時觸發十次補位 | 空出 1 個名額只會補上 1 人 |
| 補位與取消排隊同時發生 | 被取消的人不會被補上，名額不超賣 |
| 設備鎖可重入／互斥 | 同一執行緒重複取鎖不會卡住；另一條執行緒要等鎖釋放 |
| 忘記密碼錯誤次數 | 把 email 換成全形或大寫，錯誤次數仍算在同一個帳號 |
| 忘記密碼不洩漏帳號 | 申請與重設兩個步驟，帳號存在與否的回應完全相同 |
| 查詢帳號多次 | 不會對 member 表執行 ALTER TABLE |
| 從空資料庫執行 migration | 建出全部資料表；重複執行不會出錯、不會重跑 |

### 持續整合（GitHub Actions）

每次推送或發 PR 到 `reserve`、`reserve-refactor`，`.github/workflows/ci.yml` 會自動：

1. 啟動官方 SQL Server 2022 容器（定序與正式資料庫相同）
2. 建置整個方案
3. 執行上面全部整合測試（資料庫由 migration 從空資料庫建立）

結果顯示在 README 最上方的 CI 徽章，詳細紀錄在 GitHub 的 Actions 頁面。

網站本身也可以改連測試資料庫做手動驗證（不動到真實資料；啟動時會自動執行 migration）：

```powershell
$env:ConnectionStrings__Default = "Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=sql_db_migration_tests;Integrated Security=True;Encrypt=False;TrustServerCertificate=True;"
dotnet run --project src/SmartCommunity.Web
```

## 2. 本機啟動

```powershell
dotnet run
```

預設測試網址：
- `http://localhost:5099`
- `https://localhost:7141`

## 3. 人工測試重點

### 會員功能
- 登入
- 預約設備
- 我的預約
- 取消預約
- 取消排隊
- 忘記密碼流程

### 管理者功能
- 帳戶管理
- 設備管理
- 預約與排隊總覽
- 管理者操作紀錄
- 強制結束使用
- 取消未來預約
- 調整預約時段

## 4. Swagger API 驗證

至少驗證以下 API：
- `POST /api/account/login`
- `GET /api/account/current-user`
- `GET /api/reservations/me`
- `GET /api/reservations/planning`
- `GET /api/queues/{equipmentId}`
- `GET /api/admin/reservations/dashboard`
- `GET /api/admin/action-logs`

Swagger UI：
- `https://localhost:7141/swagger/index.html`

## 5. 注意事項

1. 若 `localhost:5099` 顯示埠號被占用，先停止舊的 `dotnet` / `sql.exe`。
2. 若忘記密碼要測真實寄信，需先設定 `appsettings.LocalSecrets.json`。
3. 測試資料若被修改，需在展示前清理成作品集用資料。
