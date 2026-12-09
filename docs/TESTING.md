# 測試說明

這份文件整理目前專案的測試現況，以及面試時應該怎麼誠實描述。

## 1. 目前實際狀況

截至目前為止：

- 專案內沒有正式的 `xUnit` / `NUnit` 測試專案
- `.github/workflows` 目前沒有 CI 測試流程
- 專案目錄中存在多份 smoke test log

例如：

- `sql/account_layer_smoketest.log`
- `sql/login_layer_smoketest.log`
- `sql/observer_smoketest.log`
- `sql/future-planning-smoke-stdout.log`

## 2. 代表什麼意思

這表示專案目前有做過一些功能驗證與冒煙測試，但還沒有整理成標準化、自動化的測試專案。

簡單講：

- 有測過
- 但還沒形成成熟的測試架構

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
cd sql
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

目前這份專案還沒有完整的自動化測試專案，例如 xUnit 或整合測試框架。不過我有看到並整理過多份 smoke test log，也能說明這些功能曾被驗證過。若要往正式工程化再走一步，我會優先把預約、排隊、登入與權限這些核心規則補成可重複執行的單元測試與整合測試。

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
