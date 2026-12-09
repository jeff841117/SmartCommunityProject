-- 0007_AddAnnouncements：第 4 階段模組二「公告」。
--
-- 1. Announcements：公告本身。
--    - Category：1 一般、2 維修、3 活動、4 緊急（名稱在 AnnouncementCategories）。
--    - PublishAt / ExpireAt：上架與下架時間（台灣時間）。ExpireAt 是 NULL 代表長期公告。
--    - IsWithdrawn：管理員手動下架（軟刪除，資料保留，操作紀錄還找得到）。
-- 2. AnnouncementTargets：發送對象的棟別。某則公告在這裡沒有任何一列，代表「全體」。
--
-- 只新增資料表，不動既有資料表，正式資料庫執行後舊功能行為不變。

IF OBJECT_ID(N'dbo.Announcements', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[Announcements] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [Title] NVARCHAR(100) NOT NULL,
        [Content] NVARCHAR(4000) NOT NULL,
        [Category] INT NOT NULL,
        [IsPinned] BIT NOT NULL CONSTRAINT [DF_Announcements_IsPinned] DEFAULT ((0)),
        [PublishAt] DATETIME NOT NULL,
        [ExpireAt] DATETIME NULL,
        [IsWithdrawn] BIT NOT NULL CONSTRAINT [DF_Announcements_IsWithdrawn] DEFAULT ((0)),
        [WithdrawnAt] DATETIME NULL,
        [CreatedBy] INT NOT NULL,
        [CreatedAt] DATETIME NOT NULL,
        [UpdatedAt] DATETIME NULL,
        CONSTRAINT [PK_Announcements] PRIMARY KEY CLUSTERED ([Id])
    );

    -- 前台查詢「目前上架中」的公告用。
    CREATE INDEX [IX_Announcements_Publish] ON dbo.[Announcements]([IsWithdrawn], [PublishAt]) INCLUDE ([ExpireAt]);
END
GO

IF OBJECT_ID(N'dbo.AnnouncementTargets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[AnnouncementTargets] (
        [AnnouncementId] INT NOT NULL,
        [Building] NVARCHAR(10) NOT NULL,
        CONSTRAINT [PK_AnnouncementTargets] PRIMARY KEY CLUSTERED ([AnnouncementId], [Building]),
        CONSTRAINT [FK_AnnouncementTargets_Announcements] FOREIGN KEY ([AnnouncementId])
            REFERENCES dbo.[Announcements]([Id]) ON DELETE CASCADE
    );
END
GO
