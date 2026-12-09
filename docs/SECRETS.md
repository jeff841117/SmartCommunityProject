# Secrets 與敏感設定說明

這份文件整理目前專案的敏感設定方式，以及它和 `.env.example` 的關係。

## 1. 目前專案實際做法

這個專案目前不是用 `.env` 當主要秘密設定來源，而是使用：

- `src/SmartCommunity.Web/appsettings.json`
- `src/SmartCommunity.Web/appsettings.LocalSecrets.example.json`
- `src/SmartCommunity.Web/appsettings.LocalSecrets.json`（本機自行建立，不進版控）

### 設定的覆蓋順序

後面的會蓋掉前面的：

1. `appsettings.json`
2. `appsettings.{環境}.json`
3. `appsettings.LocalSecrets.json`
4. 環境變數（例如 pm2 的 `env`）
5. 命令列參數

所以環境變數可以蓋掉機密檔。例如要暫時停用寄信，可設 `PasswordResetEmail__EnablePythonBridge=false`。
反過來說，若在 pm2 加了與機密檔同名的環境變數（例如 `PasswordResetEmail__SenderPassword`），會以環境變數為準。

## 2. 建議做法

先複製：

- `src/SmartCommunity.Web/appsettings.LocalSecrets.example.json`

建立成本機檔案：

- `src/SmartCommunity.Web/appsettings.LocalSecrets.json`

主要放：

- Gmail 帳號
- Gmail app password
- Python bridge 開關
- SMTP host / port

## 3. 目前 example 檔內容用途

目前 example 檔主要對應：

- 忘記密碼寄信流程
- Python 郵件 bridge

所以它本質上已經扮演「專案 secrets 範例檔」的角色，只是不是用 `.env.example` 命名。

## 4. `.env.example` 目前狀態

目前 repo 根目錄沒有：

- `.env.example`

這代表：

- 專案不是環境變數優先的配置風格
- 目前比較偏 ASP.NET Core `appsettings` 風格

## 5. 面試時怎麼講

你可以這樣說：

目前這份專案用 `appsettings.LocalSecrets.json` 來處理本機敏感設定，並提供 `appsettings.LocalSecrets.example.json` 作為範例。也就是說它已經有「不要把密碼直接寫死進版控」的概念，但如果再往正式環境走，我會再把它整理成更完整的環境變數或 Secret Manager 流程，並補上 `.env.example` 或對應部署平台的 secrets 設定方式。

## 6. 目前可改善的地方

### 1. `.gitignore` 需要更完整

目前 `.gitignore` 還沒有明確列出：

- `src/SmartCommunity.Web/appsettings.LocalSecrets.json`

這是值得補上的地方。

### 2. 正式環境秘密管理還可再提升

像以下設定未來更適合：

- 用環境變數
- 用 Secret Manager
- 用雲端平台 secret store

## 7. 結論

這份專案不是完全沒有 secrets 管理，而是：

- 已經有 example secrets 檔
- 已經把本機敏感設定和正式版控內容分開
- 但命名與工程化程度還可以再提升
