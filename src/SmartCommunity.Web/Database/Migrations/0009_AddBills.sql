-- 0009_AddBills：第 4 階段模組四「帳單」。
--
-- Bills：每一戶每一期的帳單（管理費、水費、電費）。
-- - HouseholdId：哪一戶（外鍵到 Households；戶別只停用不刪除，歷史帳單一直找得到）。
-- - Period：帳期，固定 7 個字元的「年-月」，例如 2027-01（字串排序就是時間順序）。
-- - BillType：1 管理費、2 水費、3 電費（名稱在 BillTypes）。
-- - Amount：金額，最多兩位小數。
-- - DueDate：繳費期限（當天還不算逾期）。「逾期」不另外存：未繳且今天已超過 DueDate 就是逾期。
-- - Status：1 未繳、2 已繳。標記已繳時用 WHERE Status = 1 當條件，兩位管理員同時操作只有一位會成功。
-- - PaymentMethod / PaidDate / PaidRecordedBy：繳費方式（1 現金、2 轉帳）、繳費日期、由哪位管理員登記。
--
-- 唯一索引 UX_Bills_Household_Period_Type：同一戶、同一帳期、同一類型只能有一筆，
-- 批次產生重複執行、或兩位管理員同時產生，都不會出現第二筆（資料庫最後把關）。
--
-- 只新增資料表，不動既有資料表，正式資料庫執行後舊功能行為不變。

IF OBJECT_ID(N'dbo.Bills', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[Bills] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [HouseholdId] INT NOT NULL,
        [Period] CHAR(7) NOT NULL,
        [BillType] INT NOT NULL,
        [Amount] DECIMAL(10, 2) NOT NULL,
        [DueDate] DATE NOT NULL,
        [Status] INT NOT NULL CONSTRAINT [DF_Bills_Status] DEFAULT ((1)),
        [PaymentMethod] INT NULL,
        [PaidDate] DATE NULL,
        [PaidRecordedBy] INT NULL,
        [CreatedBy] INT NOT NULL,
        [CreatedAt] DATETIME NOT NULL,
        [UpdatedAt] DATETIME NULL,
        CONSTRAINT [PK_Bills] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_Bills_Households] FOREIGN KEY ([HouseholdId]) REFERENCES dbo.[Households]([Id]),
        CONSTRAINT [CK_Bills_Amount] CHECK ([Amount] > 0)
    );

    CREATE UNIQUE INDEX [UX_Bills_Household_Period_Type] ON dbo.[Bills]([HouseholdId], [Period], [BillType]);
    -- 「這一戶有幾筆未繳」與「我的帳單」用。
    CREATE INDEX [IX_Bills_Household_Status] ON dbo.[Bills]([HouseholdId], [Status]) INCLUDE ([Amount], [DueDate]);
    -- 後台依帳期篩選、排序用。
    CREATE INDEX [IX_Bills_Period] ON dbo.[Bills]([Period], [BillType]);
END
GO
