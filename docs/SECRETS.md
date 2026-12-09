# Secrets 設定說明

本專案目前不使用 `.env` 啟動，而是使用本機私密設定檔：

- `src/SmartCommunity.Web/appsettings.LocalSecrets.json`

請先複製：

- `src/SmartCommunity.Web/appsettings.LocalSecrets.example.json`

為：

- `src/SmartCommunity.Web/appsettings.LocalSecrets.json`

## 目前用途

目前這份私密設定主要提供忘記密碼寄信功能使用，包含：

- `SenderEmail`
- `SenderPassword`
- `SmtpHost`
- `SmtpPort`
- `EnablePythonBridge`

## 設定的覆蓋順序

後面的會蓋掉前面的：

1. `appsettings.json`
2. `appsettings.{環境}.json`
3. `appsettings.LocalSecrets.json`
4. 環境變數（例如 pm2 的 `env`）
5. 命令列參數

所以環境變數可以蓋掉機密檔。例如要暫時停用寄信，可設 `PasswordResetEmail__EnablePythonBridge=false`。
反過來說，若在 pm2 加了與機密檔同名的環境變數（例如 `PasswordResetEmail__SenderPassword`），會以環境變數為準。

## 注意事項

1. `appsettings.LocalSecrets.json` 不可推上 GitHub。
2. 請使用 Gmail app password，不要使用一般登入密碼。
3. 若只想做本機功能驗證、不測試真正寄信，可保留：
   - `FallbackToLogWhenUnavailable = true`
4. 若未設定寄信帳號，忘記密碼流程仍可能使用 fallback log 模式，不代表 SMTP 已真正打通。

## 範例檔位置

- `src/SmartCommunity.Web/appsettings.LocalSecrets.example.json`
