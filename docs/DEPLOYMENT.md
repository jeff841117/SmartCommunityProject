# 部署文件

這份專案目前作品集版的部署方式不是 IIS，而是：

- publish 到主機資料夾
- 用 `pm2` 啟動 `dotnet sql.dll`
- 用 `cloudflared` 對外公開

---

## 1. 部署目錄

目前正式站部署目錄：

```text
C:\inetpub\jeffsideproject
```

---

## 2. 發佈專案

在 Visual Studio：

1. 對 `sql` 專案按右鍵
2. 選 `發行`
3. 目標選 `資料夾`
4. 路徑填入：

```text
C:\inetpub\jeffsideproject
```

也可以使用 CLI：

```powershell
# 在 repo 根目錄執行；專案在 src/SmartCommunity.Web，輸出仍是 sql.dll（pm2 啟動指令不用改）
dotnet publish src/SmartCommunity.Web/SmartCommunity.Web.csproj -c Release -o C:\inetpub\jeffsideproject
```

---

## 3. 用 pm2 啟動 ASP.NET Core

目前作品集站台是透過 `pm2` 啟動：

```powershell
pm2 start "dotnet" --name "api" -x --cwd "C:\inetpub\jeffsideproject" -- "C:\inetpub\jeffsideproject\sql.dll" --urls "http://localhost:5089"
pm2 save
```

重點：

- `--cwd` 必須正確指到部署目錄
- 否則 ASP.NET Core 可能找不到 `wwwroot`
- 就會出現 CSS / JS 404

---

## 4. Cloudflare Tunnel

對外網址範例：

- [https://api.jeffsideproject.com](https://api.jeffsideproject.com)

Cloudflare Tunnel 會把外部請求轉到：

- `http://localhost:5089`

---

## 5. Swagger 正式站網址

若正式站啟動正常，可直接開：

- [https://api.jeffsideproject.com/swagger/index.html](https://api.jeffsideproject.com/swagger/index.html)

---

## 6. 部署後檢查項目

部署完成後，至少確認：

1. 登入頁可開
2. 設備預約頁可開
3. 我的預約頁可開
4. 後台頁面可開
5. Swagger 可開
6. `/css/...`、`/js/...` 靜態資源不是 404

---

## 7. 常見部署問題

### 1. `sql.dll` 被占用，發佈失敗
代表站台仍在執行。  
先停止舊的 `pm2` 程序或對應 `dotnet` 程序，再重新發佈。

### 2. 頁面出得來，但 CSS / JS 全部 404
通常表示：

- 發佈目錄不完整
- `pm2` 啟動時 `--cwd` 錯誤
- ASP.NET Core 沒正確指到 `wwwroot`

### 3. 正式站不是 IIS
這份作品集目前正式站不是傳統 IIS 站台模式。  
如果只檢查 `inetmgr`，可能會找不到實際站台來源。

### 4. `localhost` 可用，但外部網域失敗
優先檢查：

- `pm2 list`
- `cloudflared` 服務狀態
- DNS / tunnel 設定

### 5. 想看背景服務每分鐘的檢查紀錄

背景服務每分鐘檢查一次過期預約。這行例行紀錄是 Debug 等級，正式站預設不會寫，避免 pm2 的 log 一直變大。
要追查時，在 `appsettings.json` 的 `Logging:LogLevel` 加上下面這行，重新啟動 api 即可；查完記得拿掉。

```json
"SmartCommunity.Reservations.ExpiredReservationCheckerService": "Debug"
```
