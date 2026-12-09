-- 0003_NormalizeMemberRole：一次性把沒有角色的舊帳號設為一般使用者。
--
-- 以前這個 UPDATE 寫在 AccountRepository，網站每次啟動後第一次查帳號時執行。
-- 新帳號建立時一定會帶 role，所以只有舊資料需要修正。
UPDATE member
SET role = 'user'
WHERE role IS NULL OR LTRIM(RTRIM(role)) = '';
