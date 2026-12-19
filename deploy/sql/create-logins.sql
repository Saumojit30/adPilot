-- AdPilot database logins (data-model.md "Rules for the database login", T1).
--
-- Two logins:
--   adpilot_migrator  db_owner; used ONLY to apply EF migrations
--                     (ConnectionStrings:SqlServerMigrator).
--   adpilot_app       DML only (db_datareader + db_datawriter), NOT db_owner,
--                     cannot alter security policies; AuditLog is
--                     INSERT+SELECT only (UPDATE/DELETE denied).
--                     (ConnectionStrings:SqlServer).
--
-- Run as a server admin (sa) against the AdPilot database, e.g.:
--   sqlcmd -S localhost,1433 -d AdPilot -U sa -P <sa-password> -C \
--     -v AdPilotMigratorPassword='<strong-password>' \
--     -v AdPilotAppPassword='<strong-password>' \
--     -i deploy/sql/create-logins.sql
-- Passwords are sqlcmd variables: never commit real values.
--
-- Idempotent and order-independent: safe before or after migrations.
-- The AuditLog DENY / predicate-function GRANT are guarded on the objects
-- existing; the InitialCreate migration applies the same statements
-- conditionally if adpilot_app already exists, so either order converges.

USE [AdPilot];
GO

-- Logins (server level) ------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'adpilot_migrator')
    CREATE LOGIN [adpilot_migrator] WITH PASSWORD = N'$(AdPilotMigratorPassword)';
GO
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'adpilot_app')
    CREATE LOGIN [adpilot_app] WITH PASSWORD = N'$(AdPilotAppPassword)';
GO

-- Users (database level) -----------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'adpilot_migrator')
    CREATE USER [adpilot_migrator] FOR LOGIN [adpilot_migrator];
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'adpilot_app')
    CREATE USER [adpilot_app] FOR LOGIN [adpilot_app];
GO

-- Roles ----------------------------------------------------------------------
IF IS_ROLEMEMBER(N'db_owner', N'adpilot_migrator') = 0
    ALTER ROLE [db_owner] ADD MEMBER [adpilot_migrator];
GO
IF IS_ROLEMEMBER(N'db_datareader', N'adpilot_app') = 0
    ALTER ROLE [db_datareader] ADD MEMBER [adpilot_app];
GO
IF IS_ROLEMEMBER(N'db_datawriter', N'adpilot_app') = 0
    ALTER ROLE [db_datawriter] ADD MEMBER [adpilot_app];
GO
-- The app login must never be able to alter or bypass the security policy.
IF IS_ROLEMEMBER(N'db_owner', N'adpilot_app') = 1
    ALTER ROLE [db_owner] DROP MEMBER [adpilot_app];
GO

-- AuditLog append-only + predicate function access (post-migration objects) --
IF OBJECT_ID(N'dbo.AuditLog', N'U') IS NOT NULL
    DENY UPDATE, DELETE ON dbo.AuditLog TO adpilot_app;
GO
IF OBJECT_ID(N'Security.fn_TenantPredicate', N'IF') IS NOT NULL
    GRANT SELECT ON Security.fn_TenantPredicate TO adpilot_app;
GO
IF OBJECT_ID(N'Security.fn_MembershipPredicate', N'IF') IS NOT NULL
    GRANT SELECT ON Security.fn_MembershipPredicate TO adpilot_app;
GO
