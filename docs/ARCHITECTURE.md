# 架構說明與流程圖

這份文件是根據目前專案真實結構整理的架構說明，不是理想化的空泛分層圖。

## 1. 專案主體

目前主程式位於：

- `sql/`

技術主體為：

- `ASP.NET Core MVC (.NET 8)`
- `C#`
- `SQL Server`
- `Session`
- `Swagger`

## 2. 主要目錄

### 程式主體

- `sql/Controllers`
- `sql/Services`
- `sql/Repositories`
- `sql/Models`
- `sql/Views`
- `sql/wwwroot`

### 文件與展示素材

- `README.md`
- `docs/SETUP.md`
- `docs/DEPLOYMENT.md`
- `docs/SCREENSHOTS.md`
- `docs/screenshots/`

## 3. 實際分層

### Controller 層

負責：

- 接收 MVC 頁面請求
- 接收 API 請求
- 組合輸入輸出

代表檔案：

- `sql/Controllers/AccountController.cs`
- `sql/Controllers/EquipmentController.cs`
- `sql/Controllers/ReservationController.cs`
- `sql/Controllers/Api/ReservationsApiController.cs`

### Service 層

負責：

- 預約流程規則
- 排隊規則
- 登入者資訊整理
- 背景工作

代表檔案：

- `sql/Services/ReservationService.cs`
- `sql/Services/QueueService.cs`
- `sql/Services/CurrentUserService.cs`
- `sql/Services/ExpiredReservationCheckerService.cs`

### Repository 層

負責：

- SQL 查詢
- 新增 / 更新 / 刪除
- 資料存取邊界

代表檔案：

- `sql/Repositories/ReservationRepository.cs`
- `sql/Repositories/QueueRepository.cs`
- `sql/Repositories/AccountRepository.cs`

### Model 層

負責：

- DTO / ResponseModel / ViewModel
- 預約狀態資料
- API 回應格式

代表檔案：

- `sql/Models/ReservationModel.cs`
- `sql/Models/ApiResponseModels.cs`
- `sql/Models/FutureReservationModels.cs`

## 4. 請求流程圖

```mermaid
flowchart LR
    User["一般會員 / 管理者"] --> MVC["MVC 頁面"]
    User --> Swagger["Swagger UI"]
    MVC --> C["Controllers"]
    Swagger --> API["API Controllers"]
    C --> S["Services"]
    API --> S
    S --> R["Repositories"]
    R --> DB["SQL Server"]
```

## 5. 預約與排隊流程圖

```mermaid
flowchart TD
    A["使用者發起立即預約"] --> B["檢查登入 / 設備 / 開放時間"]
    B --> C["檢查是否已在使用或已排隊"]
    C --> D["判斷當前容量與未來保留容量"]
    D -->|可立即使用| E["建立 InProgress 預約"]
    D -->|不可立即使用| F["加入 WaitingQueue"]
    E --> G["更新設備狀態 / 後續通知"]
    F --> G
```

## 6. 正式環境對外路徑

```mermaid
flowchart LR
    Browser["外部使用者"] --> Domain["api.jeffsideproject.com"]
    Domain --> CF["Cloudflare Tunnel / Proxy"]
    CF --> Local["localhost:5089"]
    Local --> App["pm2 啟動的 dotnet sql.dll"]
```

## 7. 架構上的真實現況

這份專案不是完全從零重寫的乾淨版本，而是有重構中的痕跡。

目前可以這樣理解：

- 有明確的 `Controller / Service / Repository` 分層
- 但仍保留較舊的 `DBmanager`
- 有比較進階的元件，例如：
  - `CurrentUserService`
  - `PasswordResetEmailBridge`
  - `ExpiredReservationCheckerService`
  - Observer Pattern

這代表專案已經有架構意識，但還不是完全去耦合、完全測試化的最終型態。

## 8. 面試時怎麼講

你可以這樣說：

這份專案在架構上已經不是把邏輯都塞在 Controller，而是把流程邏輯往 Service 集中、把資料操作往 Repository 集中。不過它也保留了一些舊式資料存取寫法，所以我在學習時會同時把它當成「有分層設計的作品」和「可繼續重構的真實專案」來理解。
