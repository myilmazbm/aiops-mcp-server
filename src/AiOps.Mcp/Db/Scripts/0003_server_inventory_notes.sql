-- Which sections of a Windows server are not from its last run, and why; the Linux table has
-- the column from the start. Nothing is known about the rows that are there already.
IF COL_LENGTH('dbo.ServerInventory', 'Notes') IS NULL
    ALTER TABLE dbo.ServerInventory ADD Notes varchar(max) NULL;
