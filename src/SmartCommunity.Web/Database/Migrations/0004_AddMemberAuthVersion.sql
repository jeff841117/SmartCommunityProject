-- 0004_AddMemberAuthVersion：會員加上「登入版本號」，讓伺服器可以撤銷已發出的登入 Cookie。
--
-- 為什麼需要：登入 Cookie 本身就帶著登入資料，伺服器不保存 Session，
-- 所以登出、停用帳號、改密碼時，伺服器需要一個方法讓舊 Cookie 失效。
-- 做法：Cookie 裡記錄登入當下的版本號；每次請求比對資料庫，對不上就視為登出（見 Services/AppAuthentication.cs）。
-- 版本號在登出、停用 / 啟用、改密碼時 +1。
IF COL_LENGTH(N'dbo.member', N'authVersion') IS NULL
BEGIN
    ALTER TABLE dbo.[member]
        ADD [authVersion] INT NOT NULL CONSTRAINT [DF_member_authVersion] DEFAULT (0);
END
