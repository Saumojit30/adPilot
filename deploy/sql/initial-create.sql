IF OBJECT_ID(N'[__EFMigrationsHistory]') IS NULL
BEGIN
    CREATE TABLE [__EFMigrationsHistory] (
        [MigrationId] nvarchar(150) NOT NULL,
        [ProductVersion] nvarchar(32) NOT NULL,
        CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY ([MigrationId])
    );
END;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [AppUser] (
        [Id] uniqueidentifier NOT NULL,
        [Email] nvarchar(320) NOT NULL,
        [PasswordHash] nvarchar(512) NOT NULL,
        [DisplayName] nvarchar(200) NOT NULL,
        [CreatedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_AppUser] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [Organization] (
        [Id] uniqueidentifier NOT NULL,
        [Name] nvarchar(200) NOT NULL,
        [ReportingCurrency] char(3) NOT NULL,
        [Sensitivity] nvarchar(6) NOT NULL,
        [CreatedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_Organization] PRIMARY KEY ([Id]),
        CONSTRAINT [CK_Organization_Sensitivity] CHECK ([Sensitivity] IN ('Low', 'Medium', 'High'))
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [RefreshToken] (
        [Id] uniqueidentifier NOT NULL,
        [UserId] uniqueidentifier NOT NULL,
        [TokenHash] nvarchar(128) NOT NULL,
        [ExpiresUtc] datetime2 NOT NULL,
        [RevokedUtc] datetime2 NULL,
        [ReplacedById] uniqueidentifier NULL,
        CONSTRAINT [PK_RefreshToken] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_RefreshToken_AppUser_UserId] FOREIGN KEY ([UserId]) REFERENCES [AppUser] ([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_RefreshToken_RefreshToken_ReplacedById] FOREIGN KEY ([ReplacedById]) REFERENCES [RefreshToken] ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [AdAccount] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [Channel] nvarchar(6) NOT NULL,
        [ExternalAccountId] nvarchar(128) NOT NULL,
        [DisplayName] nvarchar(200) NOT NULL,
        [Currency] char(3) NOT NULL,
        [EncryptedCredential] nvarchar(max) NOT NULL,
        [Status] nvarchar(12) NOT NULL,
        [LastSyncUtc] datetime2 NULL,
        [LastError] nvarchar(1000) NULL,
        CONSTRAINT [PK_AdAccount] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_AdAccount_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_AdAccount_Channel] CHECK ([Channel] IN ('Google', 'Meta', 'Amazon')),
        CONSTRAINT [CK_AdAccount_Status] CHECK ([Status] IN ('Connected', 'Disconnected', 'Error')),
        CONSTRAINT [FK_AdAccount_Organization_OrganizationId] FOREIGN KEY ([OrganizationId]) REFERENCES [Organization] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [AuditLog] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [UserId] uniqueidentifier NULL,
        [Action] nvarchar(100) NOT NULL,
        [Target] nvarchar(200) NOT NULL,
        [DetailJson] nvarchar(max) NULL,
        [CorrelationId] nvarchar(64) NULL,
        [CreatedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_AuditLog] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_AuditLog_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [FK_AuditLog_AppUser_UserId] FOREIGN KEY ([UserId]) REFERENCES [AppUser] ([Id]),
        CONSTRAINT [FK_AuditLog_Organization_OrganizationId] FOREIGN KEY ([OrganizationId]) REFERENCES [Organization] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [BudgetPlan] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [PeriodStart] date NOT NULL,
        [PeriodEnd] date NOT NULL,
        [TotalBudget] decimal(18,4) NOT NULL,
        CONSTRAINT [PK_BudgetPlan] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_BudgetPlan_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_BudgetPlan_Period] CHECK ([PeriodEnd] >= [PeriodStart]),
        CONSTRAINT [CK_BudgetPlan_TotalBudget] CHECK ([TotalBudget] >= 0),
        CONSTRAINT [FK_BudgetPlan_Organization_OrganizationId] FOREIGN KEY ([OrganizationId]) REFERENCES [Organization] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [Invitation] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [Email] nvarchar(320) NOT NULL,
        [Role] nvarchar(7) NOT NULL,
        [TokenHash] nvarchar(128) NOT NULL,
        [ExpiresUtc] datetime2 NOT NULL,
        [AcceptedUtc] datetime2 NULL,
        CONSTRAINT [PK_Invitation] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_Invitation_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_Invitation_Role] CHECK ([Role] IN ('Owner', 'Admin', 'Analyst', 'Viewer')),
        CONSTRAINT [FK_Invitation_Organization_OrganizationId] FOREIGN KEY ([OrganizationId]) REFERENCES [Organization] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [Membership] (
        [UserId] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [Role] nvarchar(7) NOT NULL,
        CONSTRAINT [PK_Membership] PRIMARY KEY ([UserId], [OrganizationId]),
        CONSTRAINT [CK_Membership_Role] CHECK ([Role] IN ('Owner', 'Admin', 'Analyst', 'Viewer')),
        CONSTRAINT [FK_Membership_AppUser_UserId] FOREIGN KEY ([UserId]) REFERENCES [AppUser] ([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_Membership_Organization_OrganizationId] FOREIGN KEY ([OrganizationId]) REFERENCES [Organization] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [Report] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [RequestedBy] uniqueidentifier NOT NULL,
        [Prompt] nvarchar(2000) NOT NULL,
        [FromDate] date NOT NULL,
        [ToDate] date NOT NULL,
        [Status] nvarchar(9) NOT NULL,
        [ContentMarkdown] nvarchar(max) NULL,
        [ModelName] nvarchar(128) NULL,
        [PromptVersion] nvarchar(64) NULL,
        [CreatedUtc] datetime2 NOT NULL,
        [CompletedUtc] datetime2 NULL,
        CONSTRAINT [PK_Report] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_Report_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_Report_DateRange] CHECK ([ToDate] >= [FromDate]),
        CONSTRAINT [CK_Report_Status] CHECK ([Status] IN ('Queued', 'Running', 'Completed', 'Failed')),
        CONSTRAINT [FK_Report_AppUser_RequestedBy] FOREIGN KEY ([RequestedBy]) REFERENCES [AppUser] ([Id]),
        CONSTRAINT [FK_Report_Organization_OrganizationId] FOREIGN KEY ([OrganizationId]) REFERENCES [Organization] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [Campaign] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [AdAccountId] uniqueidentifier NOT NULL,
        [Channel] nvarchar(6) NOT NULL,
        [ExternalCampaignId] nvarchar(128) NOT NULL,
        [Name] nvarchar(300) NOT NULL,
        [Status] nvarchar(8) NOT NULL,
        [DailyBudget] decimal(18,4) NULL,
        CONSTRAINT [PK_Campaign] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_Campaign_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_Campaign_Channel] CHECK ([Channel] IN ('Google', 'Meta', 'Amazon')),
        CONSTRAINT [CK_Campaign_DailyBudget] CHECK ([DailyBudget] IS NULL OR [DailyBudget] >= 0),
        CONSTRAINT [CK_Campaign_Status] CHECK ([Status] IN ('Active', 'Paused', 'Archived')),
        CONSTRAINT [FK_Campaign_AdAccount_OrganizationId_AdAccountId] FOREIGN KEY ([OrganizationId], [AdAccountId]) REFERENCES [AdAccount] ([OrganizationId], [Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [SyncRun] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [AdAccountId] uniqueidentifier NOT NULL,
        [FromDate] date NOT NULL,
        [ToDate] date NOT NULL,
        [Status] nvarchar(9) NOT NULL,
        [StartedUtc] datetime2 NOT NULL,
        [FinishedUtc] datetime2 NULL,
        [RowsUpserted] int NOT NULL,
        [Error] nvarchar(1000) NULL,
        CONSTRAINT [PK_SyncRun] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_SyncRun_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_SyncRun_DateRange] CHECK ([ToDate] >= [FromDate]),
        CONSTRAINT [CK_SyncRun_RowsUpserted] CHECK ([RowsUpserted] >= 0),
        CONSTRAINT [CK_SyncRun_Status] CHECK ([Status] IN ('Running', 'Succeeded', 'Failed')),
        CONSTRAINT [FK_SyncRun_AdAccount_OrganizationId_AdAccountId] FOREIGN KEY ([OrganizationId], [AdAccountId]) REFERENCES [AdAccount] ([OrganizationId], [Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [BudgetChannelLimit] (
        [PlanId] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [Channel] nvarchar(6) NOT NULL,
        [MinAmount] decimal(18,4) NULL,
        [MaxAmount] decimal(18,4) NULL,
        CONSTRAINT [PK_BudgetChannelLimit] PRIMARY KEY ([OrganizationId], [PlanId], [Channel]),
        CONSTRAINT [CK_BudgetChannelLimit_Channel] CHECK ([Channel] IN ('Google', 'Meta', 'Amazon')),
        CONSTRAINT [CK_BudgetChannelLimit_MaxAmount] CHECK ([MaxAmount] IS NULL OR [MaxAmount] >= 0),
        CONSTRAINT [CK_BudgetChannelLimit_MinAmount] CHECK ([MinAmount] IS NULL OR [MinAmount] >= 0),
        CONSTRAINT [CK_BudgetChannelLimit_MinLeMax] CHECK ([MinAmount] IS NULL OR [MaxAmount] IS NULL OR [MinAmount] <= [MaxAmount]),
        CONSTRAINT [FK_BudgetChannelLimit_BudgetPlan_OrganizationId_PlanId] FOREIGN KEY ([OrganizationId], [PlanId]) REFERENCES [BudgetPlan] ([OrganizationId], [Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [Recommendation] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [PlanId] uniqueidentifier NOT NULL,
        [FromChannel] nvarchar(6) NOT NULL,
        [ToChannel] nvarchar(6) NOT NULL,
        [Amount] decimal(18,4) NOT NULL,
        [ExpectedImpactLow] decimal(18,4) NOT NULL,
        [ExpectedImpactHigh] decimal(18,4) NOT NULL,
        [Reason] nvarchar(1000) NOT NULL,
        [Status] nvarchar(8) NOT NULL,
        [DecidedBy] uniqueidentifier NULL,
        [DecidedUtc] datetime2 NULL,
        CONSTRAINT [PK_Recommendation] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_Recommendation_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_Recommendation_Amount] CHECK ([Amount] >= 0),
        CONSTRAINT [CK_Recommendation_DifferentChannels] CHECK ([FromChannel] <> [ToChannel]),
        CONSTRAINT [CK_Recommendation_FromChannel] CHECK ([FromChannel] IN ('Google', 'Meta', 'Amazon')),
        CONSTRAINT [CK_Recommendation_Status] CHECK ([Status] IN ('Pending', 'Accepted', 'Rejected')),
        CONSTRAINT [CK_Recommendation_ToChannel] CHECK ([ToChannel] IN ('Google', 'Meta', 'Amazon')),
        CONSTRAINT [FK_Recommendation_AppUser_DecidedBy] FOREIGN KEY ([DecidedBy]) REFERENCES [AppUser] ([Id]),
        CONSTRAINT [FK_Recommendation_BudgetPlan_OrganizationId_PlanId] FOREIGN KEY ([OrganizationId], [PlanId]) REFERENCES [BudgetPlan] ([OrganizationId], [Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [ReportToolCall] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [ReportId] uniqueidentifier NOT NULL,
        [ToolName] nvarchar(100) NOT NULL,
        [ArgumentsJson] nvarchar(max) NOT NULL,
        [ResultHash] nvarchar(128) NOT NULL,
        [RowCount] int NOT NULL,
        [LatencyMs] bigint NOT NULL,
        [CreatedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_ReportToolCall] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_ReportToolCall_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_ReportToolCall_LatencyMs] CHECK ([LatencyMs] >= 0),
        CONSTRAINT [CK_ReportToolCall_RowCount] CHECK ([RowCount] >= 0),
        CONSTRAINT [FK_ReportToolCall_Report_OrganizationId_ReportId] FOREIGN KEY ([OrganizationId], [ReportId]) REFERENCES [Report] ([OrganizationId], [Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [Anomaly] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [CampaignId] uniqueidentifier NOT NULL,
        [MetricName] nvarchar(15) NOT NULL,
        [MetricDate] date NOT NULL,
        [Observed] decimal(18,4) NOT NULL,
        [Expected] decimal(18,4) NOT NULL,
        [Score] decimal(18,4) NOT NULL,
        [Severity] nvarchar(6) NOT NULL,
        [Status] nvarchar(12) NOT NULL,
        [Explanation] nvarchar(1000) NOT NULL,
        [ResolvedBy] uniqueidentifier NULL,
        [ResolvedUtc] datetime2 NULL,
        CONSTRAINT [PK_Anomaly] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_Anomaly_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_Anomaly_MetricName] CHECK ([MetricName] IN ('Spend', 'Impressions', 'Clicks', 'Conversions', 'ConversionValue', 'Ctr', 'Cpc', 'Cpa', 'Roas')),
        CONSTRAINT [CK_Anomaly_Score] CHECK ([Score] >= 0),
        CONSTRAINT [CK_Anomaly_Severity] CHECK ([Severity] IN ('Low', 'Medium', 'High')),
        CONSTRAINT [CK_Anomaly_Status] CHECK ([Status] IN ('Open', 'Acknowledged', 'Snoozed', 'Dismissed')),
        CONSTRAINT [FK_Anomaly_AppUser_ResolvedBy] FOREIGN KEY ([ResolvedBy]) REFERENCES [AppUser] ([Id]),
        CONSTRAINT [FK_Anomaly_Campaign_OrganizationId_CampaignId] FOREIGN KEY ([OrganizationId], [CampaignId]) REFERENCES [Campaign] ([OrganizationId], [Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [DailyCampaignMetric] (
        [Id] bigint NOT NULL IDENTITY,
        [OrganizationId] uniqueidentifier NOT NULL,
        [CampaignId] uniqueidentifier NOT NULL,
        [MetricDate] date NOT NULL,
        [Spend] decimal(18,4) NOT NULL,
        [Currency] char(3) NOT NULL,
        [FxRate] decimal(18,8) NOT NULL DEFAULT 1.0,
        [Impressions] bigint NOT NULL,
        [Clicks] bigint NOT NULL,
        [Conversions] decimal(18,4) NOT NULL,
        [ConversionValue] decimal(18,4) NOT NULL,
        [SyncRunId] uniqueidentifier NULL,
        [LoadedUtc] datetime2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT [PK_DailyCampaignMetric] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_DailyCampaignMetric_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_Metric_Clicks] CHECK ([Clicks] >= 0),
        CONSTRAINT [CK_Metric_ClicksLeImpressions] CHECK ([Clicks] <= [Impressions]),
        CONSTRAINT [CK_Metric_Conversions] CHECK ([Conversions] >= 0),
        CONSTRAINT [CK_Metric_ConversionValue] CHECK ([ConversionValue] >= 0),
        CONSTRAINT [CK_Metric_FxRate] CHECK ([FxRate] > 0),
        CONSTRAINT [CK_Metric_Impressions] CHECK ([Impressions] >= 0),
        CONSTRAINT [CK_Metric_Spend] CHECK ([Spend] >= 0),
        CONSTRAINT [FK_DailyCampaignMetric_Campaign_OrganizationId_CampaignId] FOREIGN KEY ([OrganizationId], [CampaignId]) REFERENCES [Campaign] ([OrganizationId], [Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_DailyCampaignMetric_SyncRun_OrganizationId_SyncRunId] FOREIGN KEY ([OrganizationId], [SyncRunId]) REFERENCES [SyncRun] ([OrganizationId], [Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE TABLE [RawIngestion] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [SyncRunId] uniqueidentifier NOT NULL,
        [PayloadJson] nvarchar(max) NOT NULL,
        [ReceivedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_RawIngestion] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_RawIngestion_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [FK_RawIngestion_SyncRun_OrganizationId_SyncRunId] FOREIGN KEY ([OrganizationId], [SyncRunId]) REFERENCES [SyncRun] ([OrganizationId], [Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [UX_AdAccount_External] ON [AdAccount] ([OrganizationId], [Channel], [ExternalAccountId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Anomaly_Org_Status] ON [Anomaly] ([OrganizationId], [Status], [MetricDate] DESC);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Anomaly_OrganizationId_CampaignId] ON [Anomaly] ([OrganizationId], [CampaignId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Anomaly_ResolvedBy] ON [Anomaly] ([ResolvedBy]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [UX_AppUser_Email] ON [AppUser] ([Email]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_AuditLog_Org_Created] ON [AuditLog] ([OrganizationId], [CreatedUtc] DESC);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_AuditLog_UserId] ON [AuditLog] ([UserId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [UX_Campaign_External] ON [Campaign] ([OrganizationId], [AdAccountId], [ExternalCampaignId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_DailyCampaignMetric_OrganizationId_SyncRunId] ON [DailyCampaignMetric] ([OrganizationId], [SyncRunId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Metric_Org_Date] ON [DailyCampaignMetric] ([OrganizationId], [MetricDate]) INCLUDE ([Spend], [Clicks], [Impressions], [Conversions], [ConversionValue]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [UX_Metric_Natural] ON [DailyCampaignMetric] ([OrganizationId], [CampaignId], [MetricDate]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Membership_OrganizationId] ON [Membership] ([OrganizationId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [UX_Membership] ON [Membership] ([UserId], [OrganizationId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_RawIngestion_OrganizationId_SyncRunId] ON [RawIngestion] ([OrganizationId], [SyncRunId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Recommendation_DecidedBy] ON [Recommendation] ([DecidedBy]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Recommendation_OrganizationId_PlanId] ON [Recommendation] ([OrganizationId], [PlanId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_RefreshToken_ReplacedById] ON [RefreshToken] ([ReplacedById]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_RefreshToken_UserId] ON [RefreshToken] ([UserId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE UNIQUE INDEX [UX_RefreshToken_TokenHash] ON [RefreshToken] ([TokenHash]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Report_Org_Created] ON [Report] ([OrganizationId], [CreatedUtc] DESC);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_Report_RequestedBy] ON [Report] ([RequestedBy]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_ReportToolCall_OrganizationId_ReportId] ON [ReportToolCall] ([OrganizationId], [ReportId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE INDEX [IX_SyncRun_OrganizationId_AdAccountId] ON [SyncRun] ([OrganizationId], [AdAccountId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE SCHEMA Security;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE FUNCTION Security.fn_TenantPredicate(@OrganizationId uniqueidentifier)
    RETURNS TABLE
    WITH SCHEMABINDING
    AS RETURN
        SELECT 1 AS Allowed
        WHERE @OrganizationId = TRY_CAST(SESSION_CONTEXT(N'OrganizationId') AS uniqueidentifier);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE FUNCTION Security.fn_MembershipPredicate(
        @OrganizationId uniqueidentifier, @UserId uniqueidentifier)
    RETURNS TABLE
    WITH SCHEMABINDING
    AS RETURN
        SELECT 1 AS Allowed
        WHERE @OrganizationId = TRY_CAST(SESSION_CONTEXT(N'OrganizationId') AS uniqueidentifier)
           OR @UserId = TRY_CAST(SESSION_CONTEXT(N'UserId') AS uniqueidentifier);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    CREATE SECURITY POLICY Security.TenantPolicy
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[AdAccount],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[AdAccount] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[AdAccount] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Anomaly],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Anomaly] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Anomaly] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[AuditLog],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[AuditLog] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[AuditLog] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetChannelLimit],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetChannelLimit] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetChannelLimit] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetPlan],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetPlan] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetPlan] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Campaign],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Campaign] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Campaign] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[DailyCampaignMetric],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[DailyCampaignMetric] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[DailyCampaignMetric] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Invitation],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Invitation] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Invitation] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[RawIngestion],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[RawIngestion] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[RawIngestion] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Recommendation],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Recommendation] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Recommendation] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Report],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Report] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Report] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[ReportToolCall],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[ReportToolCall] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[ReportToolCall] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[SyncRun],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[SyncRun] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[SyncRun] AFTER UPDATE,
        ADD FILTER PREDICATE Security.fn_MembershipPredicate(OrganizationId, UserId) ON dbo.[Membership],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Membership] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[Membership] AFTER UPDATE
        WITH (STATE = ON);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    IF USER_ID(N'adpilot_app') IS NOT NULL
    BEGIN
        DENY UPDATE, DELETE ON dbo.AuditLog TO adpilot_app;
        GRANT SELECT ON Security.fn_TenantPredicate TO adpilot_app;
        GRANT SELECT ON Security.fn_MembershipPredicate TO adpilot_app;
    END;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261219191733_InitialCreate'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261219191733_InitialCreate', N'10.0.16');
END;

COMMIT;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220154019_T4RolesInvitationsAudit'
)
BEGIN
    ALTER TABLE [RefreshToken] ADD [OrganizationId] uniqueidentifier NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220154019_T4RolesInvitationsAudit'
)
BEGIN
    ALTER TABLE [Invitation] ADD [InvitedByUserId] uniqueidentifier NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220154019_T4RolesInvitationsAudit'
)
BEGIN
    ALTER TABLE [Invitation] ADD [RevokedUtc] datetime2 NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220154019_T4RolesInvitationsAudit'
)
BEGIN
    CREATE TABLE [InvitationTokenIndex] (
        [TokenHash] nvarchar(128) NOT NULL,
        [InvitationId] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [ExpiresUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_InvitationTokenIndex] PRIMARY KEY ([TokenHash])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220154019_T4RolesInvitationsAudit'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [UX_Invitation_Pending] ON [Invitation] ([OrganizationId], [Email]) WHERE [AcceptedUtc] IS NULL AND [RevokedUtc] IS NULL');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220154019_T4RolesInvitationsAudit'
)
BEGIN
    CREATE INDEX [IX_InvitationTokenIndex_InvitationId] ON [InvitationTokenIndex] ([InvitationId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220154019_T4RolesInvitationsAudit'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261220154019_T4RolesInvitationsAudit', N'10.0.16');
END;

COMMIT;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220161818_T6IngestionNormalization'
)
BEGIN
    ALTER TABLE [SyncRun] DROP CONSTRAINT [CK_SyncRun_Status];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220161818_T6IngestionNormalization'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [UX_SyncRun_ActivePerAccount] ON [SyncRun] ([AdAccountId]) WHERE [Status] IN (''Queued'', ''Running'')');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220161818_T6IngestionNormalization'
)
BEGIN
    EXEC(N'ALTER TABLE [SyncRun] ADD CONSTRAINT [CK_SyncRun_Status] CHECK ([Status] IN (''Queued'', ''Running'', ''Succeeded'', ''Failed''))');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220161818_T6IngestionNormalization'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261220161818_T6IngestionNormalization', N'10.0.16');
END;

COMMIT;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220174522_T7AnalyticsIndex'
)
BEGIN
    DROP INDEX [IX_Metric_Org_Date] ON [DailyCampaignMetric];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220174522_T7AnalyticsIndex'
)
BEGIN
    CREATE INDEX [IX_Metric_Org_Date] ON [DailyCampaignMetric] ([OrganizationId], [MetricDate]) INCLUDE ([Spend], [Clicks], [Impressions], [Conversions], [ConversionValue], [FxRate], [CampaignId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261220174522_T7AnalyticsIndex'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261220174522_T7AnalyticsIndex', N'10.0.16');
END;

COMMIT;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221024328_T10AnomalyDedupeSnooze'
)
BEGIN
    DROP INDEX [IX_Anomaly_OrganizationId_CampaignId] ON [Anomaly];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221024328_T10AnomalyDedupeSnooze'
)
BEGIN
    ALTER TABLE [Anomaly] ADD [SnoozedUntilUtc] datetime2 NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221024328_T10AnomalyDedupeSnooze'
)
BEGIN
    CREATE UNIQUE INDEX [UX_Anomaly_Dedupe] ON [Anomaly] ([OrganizationId], [CampaignId], [MetricName], [MetricDate]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221024328_T10AnomalyDedupeSnooze'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261221024328_T10AnomalyDedupeSnooze', N'10.0.16');
END;

COMMIT;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    DROP INDEX [IX_ReportToolCall_OrganizationId_ReportId] ON [ReportToolCall];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    ALTER TABLE [ReportToolCall] ADD [Outcome] nvarchar(32) NOT NULL DEFAULT N'';
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    ALTER TABLE [ReportToolCall] ADD [Sequence] int NOT NULL DEFAULT 0;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    ALTER TABLE [Report] ADD [Attempts] int NOT NULL DEFAULT 0;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    ALTER TABLE [Report] ADD [CitationsJson] nvarchar(max) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    ALTER TABLE [Report] ADD [FailureReason] nvarchar(512) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    ALTER TABLE [Report] ADD [StartedUtc] datetime2 NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    ALTER TABLE [Report] ADD [ViolationsJson] nvarchar(max) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    CREATE UNIQUE INDEX [UX_ReportToolCall_Org_Report_Sequence] ON [ReportToolCall] ([OrganizationId], [ReportId], [Sequence]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221140028_T14ReportsQueueOutcome'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261221140028_T14ReportsQueueOutcome', N'10.0.16');
END;

COMMIT;
GO

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221155541_T16BudgetSimulator'
)
BEGIN
    CREATE TABLE [BudgetSimulationScenario] (
        [Id] uniqueidentifier NOT NULL,
        [OrganizationId] uniqueidentifier NOT NULL,
        [CreatedBy] uniqueidentifier NOT NULL,
        [Name] nvarchar(120) NOT NULL,
        [WindowDays] int NOT NULL,
        [FromDate] date NOT NULL,
        [ToDate] date NOT NULL,
        [Currency] char(3) NOT NULL,
        [TotalDailyBudget] decimal(18,4) NOT NULL,
        [Mode] nvarchar(8) NOT NULL,
        [ModelVersion] nvarchar(32) NOT NULL,
        [AllocationsJson] nvarchar(max) NOT NULL,
        [BaselineJson] nvarchar(max) NOT NULL,
        [ProjectedJson] nvarchar(max) NOT NULL,
        [WarningsJson] nvarchar(max) NOT NULL,
        [Status] nvarchar(8) NOT NULL,
        [DecidedBy] uniqueidentifier NULL,
        [DecidedUtc] datetime2 NULL,
        [CreatedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_BudgetSimulationScenario] PRIMARY KEY ([Id]),
        CONSTRAINT [AK_BudgetSimulationScenario_OrganizationId_Id] UNIQUE ([OrganizationId], [Id]),
        CONSTRAINT [CK_BudgetSimulationScenario_DateRange] CHECK ([ToDate] >= [FromDate]),
        CONSTRAINT [CK_BudgetSimulationScenario_Mode] CHECK ([Mode] IN ('Custom', 'Optimize')),
        CONSTRAINT [CK_BudgetSimulationScenario_Status] CHECK ([Status] IN ('Saved', 'Accepted', 'Rejected')),
        CONSTRAINT [CK_BudgetSimulationScenario_TotalDailyBudget] CHECK ([TotalDailyBudget] > 0),
        CONSTRAINT [CK_BudgetSimulationScenario_WindowDays] CHECK ([WindowDays] IN (30, 60, 90)),
        CONSTRAINT [FK_BudgetSimulationScenario_AppUser_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [AppUser] ([Id]),
        CONSTRAINT [FK_BudgetSimulationScenario_AppUser_DecidedBy] FOREIGN KEY ([DecidedBy]) REFERENCES [AppUser] ([Id]),
        CONSTRAINT [FK_BudgetSimulationScenario_Organization_OrganizationId] FOREIGN KEY ([OrganizationId]) REFERENCES [Organization] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221155541_T16BudgetSimulator'
)
BEGIN
    CREATE INDEX [IX_BudgetSimulationScenario_CreatedBy] ON [BudgetSimulationScenario] ([CreatedBy]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221155541_T16BudgetSimulator'
)
BEGIN
    CREATE INDEX [IX_BudgetSimulationScenario_DecidedBy] ON [BudgetSimulationScenario] ([DecidedBy]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221155541_T16BudgetSimulator'
)
BEGIN
    CREATE INDEX [IX_BudgetSimulationScenario_Org_Created] ON [BudgetSimulationScenario] ([OrganizationId], [CreatedUtc] DESC);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221155541_T16BudgetSimulator'
)
BEGIN
    CREATE INDEX [IX_BudgetSimulationScenario_Org_Status] ON [BudgetSimulationScenario] ([OrganizationId], [Status]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221155541_T16BudgetSimulator'
)
BEGIN
    ALTER SECURITY POLICY Security.TenantPolicy
        ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetSimulationScenario],
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetSimulationScenario] AFTER INSERT,
        ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[BudgetSimulationScenario] AFTER UPDATE;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261221155541_T16BudgetSimulator'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261221155541_T16BudgetSimulator', N'10.0.16');
END;

COMMIT;
GO

