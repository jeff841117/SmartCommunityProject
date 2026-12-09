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

## 2. 專案結構：模組化單體（Modular Monolith）

一個網站、一次部署，但程式依「業務模組」分成幾個專案。新增模組（公告、住戶、快遞、帳單）時不用改動既有模組。
詳細的搬移過程與取捨見 [第 3 階段模組化交接包](./PHASE3_MODULARIZATION_PLAN.md)。

```text
SmartCommunity.sln
src/
  SmartCommunity.Web/                網站入口：Program.cs、Controllers、Views、wwwroot、appsettings、DB migration
                                     （組件名稱仍為 sql，正式站用 pm2 執行 dotnet sql.dll）
  SmartCommunity.SharedKernel/       各模組共用：台灣時鐘、資料庫連線、API 回應格式、業務例外、稽核紀錄、目前登入者
  Modules/
    SmartCommunity.Identity/         帳號、登入驗證、忘記密碼（含背景寄信佇列）
    SmartCommunity.Reservations/     設備、預約、排隊、觀察者、背景到期檢查
tests/
  SmartCommunity.Tests/              整合測試、並行測試、架構測試
```

```mermaid
flowchart TB
    Web["SmartCommunity.Web<br/>Controllers / Views / API"]
    Identity["Identity 模組"]
    Reservations["Reservations 模組"]
    Kernel["SharedKernel"]
    DB["SQL Server"]

    Web --> Identity
    Web --> Reservations
    Web --> Kernel
    Identity --> Kernel
    Reservations --> Kernel
    Identity --> DB
    Reservations --> DB
    Kernel --> DB
```

依賴規則（`ArchitectureTests` 會自動檢查，違反時測試失敗）：

- 模組只能參照 SharedKernel，**模組之間不互相參照**。例如預約模組需要「目前登入者」，用的是 SharedKernel 的 `CurrentUser`，不參照 Identity。
- SharedKernel 不參照網站或任何模組。
- 每個模組提供 `AddXxxModule()` 擴充方法註冊自己的服務，`Program.cs` 只呼叫這幾行。

每個模組內部仍是分層：

| 層 | 負責 | 例子 |
|

## 3. 文件與展示素材

- `README.md`
- `docs/SETUP.md`
- `docs/DEPLOYMENT.md`
- `docs/SCREENSHOTS.md`
- `docs/screenshots/`

## 4. 請求流程圖

```mermaid
flowchart LR
    User["一般會員 / 管理者"] --> MVC["MVC 頁面"]
    User --> Swagger["Swagger UI"]
    MVC --> C["Controllers"]
    Swagger --> API["API Controllers"]
    C --> S["模組 Services（Identity / Reservations）"]
    API --> S
    S --> R["模組 Repositories"]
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

- 已拆成模組化單體：網站、SharedKernel、Identity、Reservations 四個專案，架構測試守住依賴方向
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
