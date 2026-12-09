-- 0001_Baseline：資料庫的「基準結構」。
--
-- 這份腳本是從 2026-12-09 正式資料庫的實際結構產生的（資料表、主鍵、預設值、索引、外鍵，含原本的約束名稱）。
-- 每一段都用 IF OBJECT_ID / IF NOT EXISTS 包起來：
-- - 在既有的正式資料庫上執行：所有東西都已存在，什麼都不會改，只會在 SchemaVersions 記一筆「已執行」。
-- - 在空資料庫上執行（例如 CI、全新的測試庫）：會建出和正式資料庫一樣的結構。
--
-- 之後要改資料庫結構：不要改這份檔案，新增一份編號更大的腳本（例如 0003_AddParcelTable.sql）。
-- DbUp 會依檔名順序執行，而且每份腳本只執行一次。

IF OBJECT_ID(N'dbo.Equipment', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[Equipment] (
        [id] TINYINT IDENTITY(1,1) NOT NULL,
        [equipmentName] NVARCHAR(20) NOT NULL,
        [maxUsers] TINYINT NOT NULL,
        [availableTime] SMALLINT NOT NULL,
        [openTime] TIME(0) NOT NULL,
        [closeTime] TIME(0) NOT NULL,
        [IsEnabled] BIT NOT NULL CONSTRAINT [DF_Equipment_IsEnabled] DEFAULT ((1)),
        [CreatedAt] DATETIME NULL,
        [UpdatedAt] DATETIME NULL,
        [EquipmentCategory] NVARCHAR(20) NOT NULL CONSTRAINT [DF_Equipment_EquipmentCategory] DEFAULT (N'場館'),
        CONSTRAINT [PK_Equipment] PRIMARY KEY CLUSTERED ([id])
    );
END
GO

IF OBJECT_ID(N'dbo.member', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[member] (
        [id] INT IDENTITY(1,1) NOT NULL,
        [userName] VARCHAR(20) NOT NULL,
        [password] NVARCHAR(255) NOT NULL,
        [age] FLOAT NOT NULL,
        [role] NVARCHAR(20) NULL CONSTRAINT [DF__member__role__3C69FB99] DEFAULT ('user'),
        [email] NVARCHAR(100) NULL,
        [phone] NVARCHAR(20) NULL,
        [PasswordHash] NVARCHAR(255) NULL,
        [DisplayName] NVARCHAR(100) NULL,
        [IsActive] BIT NOT NULL CONSTRAINT [DF_member_IsActive] DEFAULT ((1)),
        [CreatedAt] DATETIME NULL,
        [UpdatedAt] DATETIME NULL,
        [RoleCode] INT NULL,
        CONSTRAINT [PK_member] PRIMARY KEY CLUSTERED ([id])
    );
END
GO

IF OBJECT_ID(N'dbo.Reservations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[Reservations] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [EquipmentId] TINYINT NOT NULL,
        [UserId] NVARCHAR(100) NOT NULL,
        [StartTime] DATETIME2(7) NOT NULL,
        [EndTime] DATETIME2(7) NULL,
        [ReservationTime] DATETIME2(7) NOT NULL,
        [Status] INT NOT NULL,
        [CreatedAt] DATETIME NULL,
        [ReservedStartTime] DATETIME NULL,
        [ReservedEndTime] DATETIME NULL,
        [DurationMinutes] INT NULL,
        [ActualStartTime] DATETIME NULL,
        [ActualEndTime] DATETIME NULL,
        [ReservationType] INT NULL,
        [CancelledAt] DATETIME NULL,
        [CancelReason] NVARCHAR(255) NULL,
        [CancelledByUserId] INT NULL,
        [EndedByType] INT NULL,
        [EndedByUserId] INT NULL,
        [Notes] NVARCHAR(500) NULL,
        CONSTRAINT [PK__Reservat__3214EC07BE398E02] PRIMARY KEY CLUSTERED ([Id])
    );
END
GO

IF OBJECT_ID(N'dbo.WaitingQueue', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[WaitingQueue] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [EquipmentId] TINYINT NOT NULL,
        [UserId] NVARCHAR(100) NOT NULL,
        [QueueTime] DATETIME2(7) NOT NULL,
        [Position] INT NOT NULL,
        [ReservationId] INT NULL,
        [QueueType] INT NULL,
        [QueueStatus] INT NULL,
        [QueuedAt] DATETIME NULL,
        [QueuePosition] INT NULL,
        [ExpectedAvailableTime] DATETIME NULL,
        [ConvertedToInProgressAt] DATETIME NULL,
        [CancelledAt] DATETIME NULL,
        [CancelReason] NVARCHAR(255) NULL,
        CONSTRAINT [PK__WaitingQ__3214EC07C59108C7] PRIMARY KEY CLUSTERED ([Id])
    );
END
GO

IF OBJECT_ID(N'dbo.PasswordResetCodes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[PasswordResetCodes] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [UserId] INT NOT NULL,
        [Email] NVARCHAR(100) NOT NULL,
        [Code] NVARCHAR(6) NOT NULL,
        [ExpiredAt] DATETIME NOT NULL,
        [UsedAt] DATETIME NULL,
        [Status] INT NOT NULL,
        [CreatedAt] DATETIME NOT NULL CONSTRAINT [DF_PasswordResetCodes_CreatedAt] DEFAULT (getdate()),
        CONSTRAINT [PK__Password__3214EC07E4591688] PRIMARY KEY CLUSTERED ([Id])
    );
END
GO

IF OBJECT_ID(N'dbo.AdminActionLogs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.[AdminActionLogs] (
        [Id] INT IDENTITY(1,1) NOT NULL,
        [AdminUserId] INT NOT NULL,
        [ActionType] INT NOT NULL,
        [TargetType] INT NOT NULL,
        [TargetId] INT NOT NULL,
        [Reason] NVARCHAR(255) NULL,
        [CreatedAt] DATETIME NOT NULL CONSTRAINT [DF_AdminActionLogs_CreatedAt] DEFAULT (getdate()),
        CONSTRAINT [PK__AdminAct__3214EC07DBEFA1A9] PRIMARY KEY CLUSTERED ([Id])
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PasswordResetCodes_Email_Status' AND object_id = OBJECT_ID(N'dbo.PasswordResetCodes'))
    CREATE NONCLUSTERED INDEX [IX_PasswordResetCodes_Email_Status] ON dbo.[PasswordResetCodes] ([Email],[Status]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Reservations_EquipmentId_Status' AND object_id = OBJECT_ID(N'dbo.Reservations'))
    CREATE NONCLUSTERED INDEX [IX_Reservations_EquipmentId_Status] ON dbo.[Reservations] ([EquipmentId],[Status]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Reservations_UserId_Status' AND object_id = OBJECT_ID(N'dbo.Reservations'))
    CREATE NONCLUSTERED INDEX [IX_Reservations_UserId_Status] ON dbo.[Reservations] ([UserId],[Status]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_WaitingQueue_EquipmentId_QueueStatus_QueuePosition' AND object_id = OBJECT_ID(N'dbo.WaitingQueue'))
    CREATE NONCLUSTERED INDEX [IX_WaitingQueue_EquipmentId_QueueStatus_QueuePosition] ON dbo.[WaitingQueue] ([EquipmentId],[QueueStatus],[QueuePosition]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.Reservations') AND referenced_object_id = OBJECT_ID(N'dbo.Equipment'))
    ALTER TABLE dbo.[Reservations] ADD CONSTRAINT [FK__Reservati__Equip__3D5E1FD2] FOREIGN KEY ([EquipmentId]) REFERENCES dbo.[Equipment] ([id]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.WaitingQueue') AND referenced_object_id = OBJECT_ID(N'dbo.Equipment'))
    ALTER TABLE dbo.[WaitingQueue] ADD CONSTRAINT [FK__WaitingQu__Equip__3E52440B] FOREIGN KEY ([EquipmentId]) REFERENCES dbo.[Equipment] ([id]);
GO

