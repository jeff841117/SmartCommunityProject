# 本機啟動與設定說明

這份文件用來說明如何在本機啟動 `ObserverPattern` 專案。

---

## 1. 環境需求

- Windows
- .NET 8 SDK
- SQL Server LocalDB
- Visual Studio 2022 或可執行 .NET CLI 的環境
- 若要測試忘記密碼寄信：
  - Python
  - Gmail app password

---

## 2. 專案位置

主要 ASP.NET Core 專案在：

- [sql](../sql)

---

## 3. 本機資料庫

目前開發版預設使用：

- `MSSQLLocalDB`

連線字串由專案內部設定提供。  
若你要改成自己的資料庫，請同步調整：

- `src/SmartCommunity.Web/Models/DBmanager.cs`
- 或你自己的本機 secrets / 設定方式

---

## 4. 本機 secrets 設定

請複製這個檔案：

- [src/SmartCommunity.Web/appsettings.LocalSecrets.example.json](../src/SmartCommunity.Web/appsettings.LocalSecrets.example.json)

建立為：

- `src/SmartCommunity.Web/appsettings.LocalSecrets.json`

這個檔案**不要進版控**，主要放：

- Gmail SMTP / app password
- 本機專用敏感設定

---

## 5. 建置與執行

切到專案目錄：

```powershell
cd src/SmartCommunity.Web
```

建置：

```powershell
dotnet build
```

執行：

```powershell
dotnet run
```

預設開發網址：

- `http://localhost:5099`
- `https://localhost:7141`

---

## 6. Swagger

啟動後可查看：

- [https://localhost:7141/swagger/index.html](https://localhost:7141/swagger/index.html)

---

## 7. 測試帳號

若本機資料庫已有展示資料，可使用你自己建立的管理者與一般會員帳號測試。

建議至少準備兩組：

- 管理者帳號
- 一般會員帳號

---

## 8. 忘記密碼寄信測試

若要啟用 Gmail SMTP：

1. 建立 Gmail app password
2. 填入 `appsettings.LocalSecrets.json`
3. 確認：
   - `EnablePythonBridge = true`
   - `SenderEmail`
   - `SenderPassword`
   - `SmtpHost`
   - `SmtpPort`

Python 腳本存在不代表已啟用寄信。預設的 `appsettings.json` 與
`appsettings.Development.json` 都將 `EnablePythonBridge` 設為 `false`，因此未載入
私密設定時，畫面會顯示「目前未啟用 Python 寄信」與測試驗證碼，並不會寄出郵件。

目前 `Program.cs` 使用 `AppContext.BaseDirectory` 作為設定根目錄，因此
`appsettings.LocalSecrets.json` 必須放在實際執行的 `sql.dll` 同一個目錄：

- 本機 Debug 執行：`src/SmartCommunity.Web/bin/Debug/net8.0/appsettings.LocalSecrets.json`
- 發佈後執行：實際發佈目錄內的 `appsettings.LocalSecrets.json`

請參考 `src/SmartCommunity.Web/appsettings.LocalSecrets.example.json` 建立私密設定，填入自己的
`SenderEmail` 與 Gmail 應用程式密碼（`SenderPassword`），並將 `EnablePythonBridge`
設為 `true`。`PythonExecutable` 必須是執行網站的帳號可使用的 Python；必要時填入
Python 執行檔的完整路徑。設定完成後重新啟動該測試站，再驗證實際收信。
私密設定檔已加入 Git 忽略規則，不要把應用程式密碼填入公開設定或範例檔。

---

## 9. 常見問題

### `localhost:5099 address already in use`
代表本機已有測試站正在跑。  
先關掉既有 `dotnet` / `sql.exe` 再重開。

### `password 欄位長度不足`
新版程式已補相容處理，但舊資料庫若結構仍落後，第一次寫入新密碼時可能會觸發欄位擴充。

### 靜態檔 / CSS / JS 沒套用
本機開發時通常與 `wwwroot` 路徑或啟動工作目錄有關。  
正式部署時請另外參考部署文件。

