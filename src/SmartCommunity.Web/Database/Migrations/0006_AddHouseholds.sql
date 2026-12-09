-- 0006_AddHouseholds：第 4 階段模組一「住戶／房號」。
--
-- 1. Households：戶別（棟別 + 樓層 + 門牌，例如「A 棟 5F-2」）。
--    同一個門牌只能建立一次（UX_Households_Address）。停用用 IsActive，不刪資料，讓快遞、帳單的歷史紀錄還找得到戶別。
-- 2. member 新增兩個欄位：
--    - HouseholdId：帳號屬於哪一戶；NULL 代表「尚未綁定」（既有帳號一開始都是 NULL，不影響登入與預約）。
--    - IsHouseholdHead：是不是戶長。
--    「每戶最多一位戶長」用篩選式唯一索引保證（UX_member_HouseholdHead），就算兩位管理員同時指定也只會成功一位。
--
-- 只新增資料表與欄位、不改既有欄位，正式資料庫執行後舊功能行為不變。
-- 注意（filtered index 的限制，和 0005 相同）：修改 member 的連線必須是 QUOTED_IDENTIFIER ON；
-- 網站與 SSMS 預設就是 ON，手動用 sqlcmd 改 member 時要加 -I 參數。

IF OBJECT_ID(N'dbo.Households', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[Households] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [Building] NVARCHAR(10) NOT NULL,
        [Floor] NVARCHAR(10) NOT NULL,
        [Unit] NVARCHAR(10) NOT NULL,
        [IsActive] BIT NOT NULL CONSTRAINT [DF_Households_IsActive] DEFAULT ((1)),
        [CreatedAt] DATETIME NOT NULL,
        [UpdatedAt] DATETIME NULL,
        CONSTRAINT [PK_Households] PRIMARY KEY CLUSTERED ([Id])
    );

    CREATE UNIQUE INDEX [UX_Households_Address] ON dbo.[Households]([Building], [Floor], [Unit]);
END
GO

IF COL_LENGTH(N'dbo.member', N'HouseholdId') IS NULL
BEGIN
    ALTER TABLE dbo.[member] ADD [HouseholdId] INT NULL
        CONSTRAINT [FK_member_Households] FOREIGN KEY REFERENCES dbo.[Households]([Id]);
END
GO

IF COL_LENGTH(N'dbo.member', N'IsHouseholdHead') IS NULL
BEGIN
    ALTER TABLE dbo.[member] ADD [IsHouseholdHead] BIT NOT NULL
        CONSTRAINT [DF_member_IsHouseholdHead] DEFAULT ((0));
END
GO

-- 依戶別查成員（住戶管理頁、我的住戶頁）用。
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_member_HouseholdId' AND object_id = OBJECT_ID(N'dbo.member'))
BEGIN
    CREATE INDEX [IX_member_HouseholdId] ON dbo.[member]([HouseholdId]) WHERE [HouseholdId] IS NOT NULL;
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_member_HouseholdHead' AND object_id = OBJECT_ID(N'dbo.member'))
BEGIN
    CREATE UNIQUE INDEX [UX_member_HouseholdHead] ON dbo.[member]([HouseholdId]) WHERE [IsHouseholdHead] = 1;
END
GO
