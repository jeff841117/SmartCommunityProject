-- 0005_AddMemberUniqueIndexes：帳號名稱、電子郵件不可重複。
--
-- 為什麼需要：登入用帳號名稱找人、忘記密碼用 email 找人，兩者都只取第一筆；
-- 如果允許重複，就可能登入成別人、或把重設密碼驗證碼寄到別人的帳號上。
-- 註冊時程式會先檢查並給中文提示（見 Repositories/AccountRepository.cs 的 CreateAccount），
-- 這裡的唯一索引是最後一道防線：就算兩個人同時送出同一個帳號，資料庫也只會收一筆。
--
-- email 可以不填（存成 NULL），所以 email 的索引只管有填的資料（filtered index）。
-- 資料庫預設定序不分大小寫，所以 Jeff@x.com 與 jeff@x.com 視為同一個 email。
--
-- 注意（filtered index 的限制）：之後新增 / 修改 / 刪除 member 的連線必須是 QUOTED_IDENTIFIER ON。
-- 網站（Microsoft.Data.SqlClient）與 SSMS 預設就是 ON，不受影響；
-- 但 sqlcmd 預設是 OFF，手動用 sqlcmd 改 member 時要加 -I 參數，否則會出現錯誤 1934。
--
-- 安全起見：若既有資料已經有重複，不建立索引（避免網站啟動失敗），只留下訊息；
-- 之後清掉重複資料，再新增一份 migration 補建索引即可。

-- 早期資料可能把「沒填 email」存成空字串；統一改成 NULL（程式讀取時本來就把 NULL 當成空字串），
-- 否則多個空字串會被唯一索引視為重複。
UPDATE dbo.[member] SET email = NULL WHERE email IS NOT NULL AND LTRIM(RTRIM(email)) = N'';

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_member_userName' AND object_id = OBJECT_ID(N'dbo.member'))
BEGIN
    IF EXISTS (SELECT userName FROM dbo.[member] GROUP BY userName HAVING COUNT(*) > 1)
        PRINT N'member.userName 已有重複資料，略過建立 UX_member_userName。';
    ELSE
        CREATE UNIQUE INDEX [UX_member_userName] ON dbo.[member]([userName]);
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_member_email' AND object_id = OBJECT_ID(N'dbo.member'))
BEGIN
    IF EXISTS (SELECT email FROM dbo.[member] WHERE email IS NOT NULL GROUP BY email HAVING COUNT(*) > 1)
        PRINT N'member.email 已有重複資料，略過建立 UX_member_email。';
    ELSE
        CREATE UNIQUE INDEX [UX_member_email] ON dbo.[member]([email]) WHERE [email] IS NOT NULL;
END
