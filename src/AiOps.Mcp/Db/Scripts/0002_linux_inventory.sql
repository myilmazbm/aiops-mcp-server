-- Snapshots of the Linux servers: one row per server, upserted, no history. A table of its
-- own because the sections differ, and because a Linux and a Windows server may share a name.
-- varchar is enough for the JSON: the serializer writes everything outside ASCII as \uXXXX.
IF NOT EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id
               WHERE s.name = 'dbo' AND t.name = 'LinuxInventory')
BEGIN
    CREATE TABLE dbo.LinuxInventory
    (
        ServerName     nvarchar(255)  NOT NULL CONSTRAINT PK_LinuxInventory PRIMARY KEY,
        CollectedAtUtc datetime2(0)   NOT NULL,
        Os             varchar(max)   NULL,
        Services       varchar(max)   NULL,
        Software       varchar(max)   NULL,
        Ports          varchar(max)   NULL,
        Disks          varchar(max)   NULL,
        Network        varchar(max)   NULL,
        Timers         varchar(max)   NULL,
        Notes          varchar(max)   NULL
    );
END
