# 測試說明

本文件說明作品集版本目前建議的最小驗證流程。

## 1. 基本建置

```powershell
cd sql
dotnet build
```

預期結果：
- Build 成功
- 無新增 error

## 1-1. 自動化整合測試（tests/sql.Tests）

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
dotnet test tests/sql.Tests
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
dotnet run --project sql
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
