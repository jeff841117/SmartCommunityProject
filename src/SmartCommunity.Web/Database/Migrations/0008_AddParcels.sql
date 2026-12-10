-- 0008_AddParcels：第 4 階段模組三「快遞」。
--
-- Parcels：管理室代收的包裹。
-- - HouseholdId：收件的戶別（外鍵到 Households；戶別只停用不刪除，歷史紀錄一直找得到）。
-- - Status：1 待領取、2 已領取、3 已退回（名稱在 ParcelStatuses）。
--   狀態只能從「待領取」改成另外兩種，改的時候用 WHERE Status = 1 當條件，
--   兩位管理員同時操作同一件，只有一位會成功。
-- - PickedUpBy / PickedUpAt：領取人（文字，例如「本人」「代領：王小明」）與領取時間。
-- - ReturnReason / ReturnedAt：退回原因與時間。
--
-- 只新增資料表，不動既有資料表，正式資料庫執行後舊功能行為不變。

IF OBJECT_ID(N'dbo.Parcels', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[Parcels] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [HouseholdId] INT NOT NULL,
        [Carrier] NVARCHAR(30) NOT NULL,
        [TrackingNumber] NVARCHAR(50) NULL,
        [Description] NVARCHAR(100) NOT NULL,
        [ReceivedAt] DATETIME NOT NULL,
        [Status] INT NOT NULL CONSTRAINT [DF_Parcels_Status] DEFAULT ((1)),
        [PickedUpBy] NVARCHAR(30) NULL,
        [PickedUpAt] DATETIME NULL,
        [ReturnReason] NVARCHAR(200) NULL,
        [ReturnedAt] DATETIME NULL,
        [CreatedBy] INT NOT NULL,
        [CreatedAt] DATETIME NOT NULL,
        [UpdatedAt] DATETIME NULL,
        CONSTRAINT [PK_Parcels] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_Parcels_Households] FOREIGN KEY ([HouseholdId]) REFERENCES dbo.[Households]([Id])
    );

    -- 「這一戶有幾件待領取」與「我的快遞」用。
    CREATE INDEX [IX_Parcels_Household_Status] ON dbo.[Parcels]([HouseholdId], [Status]) INCLUDE ([ReceivedAt]);
    -- 後台依收件時間篩選、排序用。
    CREATE INDEX [IX_Parcels_ReceivedAt] ON dbo.[Parcels]([ReceivedAt]);
END
GO
