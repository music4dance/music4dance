# Analyze Usage Logs

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-26

## When to use

Answering "what are real visitors doing?": popular pages, landing pages, most-viewed songs,
crawler patterns. How the data is recorded, and what the pages show, is in
[usage-tracking](../observability/usage-tracking.md#analysis-pages).

## Prerequisites / access

- A `siteAdmin` account. The pages are under `/UsageLog/`.
- For heavy analysis, a **local** copy of the data is better. In production every page reads a
  date window of at most 365 days (see
  [usage-tracking § Analysis pages](../observability/usage-tracking.md#analysis-pages)), with a
  60-second timeout; the **All** window, and any query over the whole table, is local only. Add
  the extra indexes below locally only.

## Saving and loading usage data

Usage analysis is normally run locally against a copy of the production `UsageLog` table. The
production app exports new rows to blob storage every night, and **Pull usage from production**
on the local Backup & Restore page loads whatever the local table doesn't have yet.

### Saving (the export from production)

Nothing to do by hand. `UsageLogExportService` writes new rows every night (10:00 UTC, and 10
minutes after the app starts) to container `usage-logs` in `m4dlogs`, as
`daily/usage-<yyyy-MM-dd>-<firstId>-<lastId>.tsv.gz`. Rows before the export started are in
`archive/usage-<yyyy-MM>-<firstId>-<lastId>.tsv.gz`, one file per month, written once by
[usage-log-archive](usage-log-archive.md). Both are kept indefinitely. How the export works, its
settings and its one-time setup are in
[usage-tracking § Export to blob storage](../observability/usage-tracking.md#export-to-blob-storage).

To have the files on disk (the Mac mini's daily job does this every morning):

```powershell
python -I .claude/skills/analyze-logs/fetch_logs.py usage    # --daily-only skips the 320 MB archive
```

They go to `local/logs/usage/archive/` and `local/logs/usage/daily/`. Only files that aren't
already there are downloaded; the files never change.

For a classification of the whole history straight from those files, with no database (user-agent
groups by month, hits per id per day, the heaviest ids, what a per-id cap would drop), run
`python -I scripts/usage-log-classify.py`. It takes about 80 seconds. The last results are in
[usage-tracking § Classification, 2026-12-26](../observability/usage-tracking.md#classification-2026-12-26).

### File format

- Gzip-compressed, tab-separated, UTF-8 without a byte order mark, LF line ends, one row per
  `UsageLog` record
- First row is a header whose column names match the `UsageLog` properties
  ([UsageLog.cs](../../m4dModels/UsageLog.cs)): `Id`, `UsageId`, `UserName`, `Date`, `Page`,
  `Query`, `Filter`, `Referrer`, `UserAgent`
- `Id` is production's. Each file holds the rows with Ids from the first to the last in its
  name, in order (with the gaps an identity column has). The files' ranges touch end to end
  (each starts one past the previous file's last `Id`), so a gap between two files means a file
  is missing. `Date` is round-trip format
  (`2026-12-26T01:02:03.1234567-08:00`); a null is an empty field.
- Written by `UsageLogTsv.Write` and `scripts/usage-log-export.cs` (the same format), read by
  [UsageLogTsv.cs](../../m4d/Utilities/UsageLogTsv.cs) (CsvHelper, tab separator,
  `CsvMode.NoEscape`). Fields are **not** quoted or escaped, so the writers turn tabs, carriage
  returns and newlines inside a value into spaces. Columns are matched by header name, so order
  doesn't matter and extra columns are ignored; a missing column or an unparseable `Id`/`Date`
  fails the load. Covered by `m4d.Tests/Utilities/UsageLogTsvTests.cs`

### Loading (import into a local database)

The loaders live on the admin **Backup & Restore** page (`/Admin/Backups`, "Load usage data"),
require the `siteAdmin` role, and are hidden when the environment is Production. Progress shows
in the admin task monitor.

| Option | Action | Use when | Ids | Existing rows |
| --- | --- | --- | --- | --- |
| **Pull usage from production** | `Admin/Backups/PullUsage` | Normally: brings the local table up to date | Production's | Kept; only rows above the highest production `Id` loaded are added |
| **Load (incremental)** | `Admin/Backups/LoadUsage` (browser file upload) | One file, by hand | New, or production's with **Keep Ids** | Kept (appended) |
| **Load from AppData** | `Admin/Backups/LoadUsageFromAppData` | Files too large to upload (>2 GB) | New, or production's with **Keep Ids** | Truncated by default |

**Pull usage from production:**

1. Sign in with `az login` as an account with **Storage Blob Data Reader** (or Contributor) on
   `m4dlogs`. The pull uses that sign-in (or Visual Studio's or VS Code's), not the app's
   service principal.
2. On `/Admin/Backups`, click **Pull usage from production**. The first time, if the local table
   was loaded by the older loaders (new Ids), or has rows the local site wrote before this pull
   existed, check **Truncate the table first**: otherwise its highest `Id` means nothing.
3. It lists the files in `local/logs/usage/` and in the container, reads the ones with rows
   above the local `MAX(Id)` in Id order, downloads into `local/logs/usage/` any that aren't on
   disk, and bulk-inserts the new rows (`SqlBulkCopy` with `KeepIdentity`). The task monitor
   ends with the row count and the Id range. If the container can't be listed (signed out, no
   network), it loads the files on disk and says so.
   - If no file has the Ids after the last one loaded (say only `daily/` is on disk and the
     container can't be listed), it stops there and names the missing Ids rather than load past
     them: the next pull starts after the highest `Id` loaded, so skipped Ids would never come in.
   - Rows the local site writes itself (its own page views) get Ids from
     1,000,000,000,000 up: each pull, and each **Keep Ids** load, moves the table's identity there
     first. So they never take an `Id` a later pull needs, and the pull starts after the highest
     `Id` below that.
4. The first full pull is about 5.4 million rows (the whole archive) and takes a while. After
   that, a pull adds a few hundred rows a day.

`UsageLog:LocalFolder` and `UsageLog:PullContainer` override the folder (default
`local/logs/usage` beside `m4d/`) and the container URL.

**Load from AppData steps:**

1. Copy the file (`.tsv`, or `.tsv.gz`) into the app's `AppData` folder (created at startup):
   `m4d/wwwroot/AppData/` locally, or `/home/data/m4d/AppData/` on an App Service (see
   [transfer-files-to-app-service](transfer-files-to-app-service.md)). The default file name is
   `usage.tsv`; any plain file name in that folder is accepted.
2. Set the file name and batch size. Leave **Truncate the table first** checked for a full
   reload (it runs `TRUNCATE TABLE UsageLog`). Check **Keep Ids** for an export file.
3. Submit and watch the task monitor for the final record count.

Then open the Usage Log pages. Nothing is cached, so they show the new data right away. Pick the
**All** window to see rows older than a year.

**Caveats:**

- Locally, `dotnet clean` runs `m4d`'s `clean-client` target, which deletes all of `wwwroot`,
  including `wwwroot/AppData`. Re-copy the file after a clean. (`local/logs/usage` isn't touched.)
- Without **Keep Ids**, the loaders don't de-duplicate: loading a file that overlaps existing
  rows produces duplicates. With it (and in the pull), rows at or below the table's highest
  production `Id` are skipped, so a rerun adds nothing.
- Don't mix the two on one table: a row loaded with a new Id can sit above production's Ids and
  hide them from the next pull. Truncate and pull again if that happens.
- For a large local table, add the [local performance indexes](#local-performance-indexes) after
  loading, not before — inserts are much faster without them.

## Steps

1. Open **`/UsageLog/Pages`** and pick a filter combination from the table under "Key insights"
   below. The defaults (other pages, base URL, multi-hit users, bots excluded) answer "what do
   engaged real users look at?"
2. Drill into a page with **`PageLog`**. For `/song/details/{id}` pages, the header shows the
   song's title and artist.
3. For a single visitor or account, use **`IdLog(usageId)`** or **`UserLog(user)`**. Use
   **`DayLog(day)`** for one day's raw rows (0 today, -1 yesterday).
4. **`Index`** lists high-use tracking IDs (more than 5 hits in the window).
5. Every summary page has a **Window** row: 7, 30 (the default), 90 or 365 days, and **All**
   outside Production. If a query fails, the summary pages pause for 15 minutes and say so; use
   **Retry Now** to run again sooner, ideally with a shorter window.

## Local performance indexes

Run these against your **local** database only.

Run these in SSMS against your LocalDB:

```sql
-- Connect to: (localdb)\MSSQLLocalDB
-- Database: m4d (or your database name)

-- Drop existing indexes first (if they exist)
DROP INDEX IF EXISTS IX_UsageLog_UsageId ON dbo.UsageLog;
DROP INDEX IF EXISTS IX_UsageLog_Page ON dbo.UsageLog;
DROP INDEX IF EXISTS IX_UsageLog_UserName ON dbo.UsageLog;
DROP INDEX IF EXISTS IX_UsageLog_Date ON dbo.UsageLog;
GO

-- Primary index for high-use users query (Index page, GROUP BY UsageId)
-- Also supports IdLog and user hit filter subqueries
CREATE NONCLUSTERED INDEX IX_UsageLog_UsageId 
ON dbo.UsageLog ([UsageId]) 
INCLUDE ([UserName], [Date], [Page]);
GO

-- Index for Pages query (GROUP BY Page with various filters)
CREATE NONCLUSTERED INDEX IX_UsageLog_Page 
ON dbo.UsageLog ([Page]) 
INCLUDE ([UsageId], [Date]);
GO

-- Index for UserLog query (WHERE UserName = @user ORDER BY Id DESC)
CREATE NONCLUSTERED INDEX IX_UsageLog_UserName 
ON dbo.UsageLog ([UserName], [Id] DESC);
GO

-- Index for Date filters (DayLog, and the window's Date >= @from)
CREATE NONCLUSTERED INDEX IX_UsageLog_Date 
ON dbo.UsageLog ([Date] DESC, [Id] DESC);
GO

-- Verify indexes were created
SELECT 
    i.name AS IndexName,
    i.type_desc AS IndexType,
    STRING_AGG(c.name, ', ') WITHIN GROUP (ORDER BY ic.key_ordinal) AS Columns
FROM sys.indexes i
JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE i.object_id = OBJECT_ID('dbo.UsageLog')
  AND i.name LIKE 'IX_UsageLog_%'
GROUP BY i.name, i.type_desc;
```

### EF Core Migration (if deploying to cloud)

If you decide to add these indexes to the production database, create a migration:

```csharp
public partial class AddUsageLogIndexes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Index for GROUP BY UsageId queries
        migrationBuilder.CreateIndex(
            name: "IX_UsageLog_UsageId",
            table: "UsageLog",
            column: "UsageId")
            .Annotation("SqlServer:Include", new[] { "UserName", "Date", "Page" });

        // Index for GROUP BY Page queries
        migrationBuilder.CreateIndex(
            name: "IX_UsageLog_Page",
            table: "UsageLog",
            column: "Page")
            .Annotation("SqlServer:Include", new[] { "UsageId", "Date" });

        // Index for UserLog queries
        migrationBuilder.CreateIndex(
            name: "IX_UsageLog_UserName",
            table: "UsageLog",
            columns: new[] { "UserName", "Id" });

        // Index for DayLog queries
        migrationBuilder.CreateIndex(
            name: "IX_UsageLog_Date",
            table: "UsageLog",
            columns: new[] { "Date", "Id" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_UsageLog_UsageId", table: "UsageLog");
        migrationBuilder.DropIndex(name: "IX_UsageLog_Page", table: "UsageLog");
        migrationBuilder.DropIndex(name: "IX_UsageLog_UserName", table: "UsageLog");
        migrationBuilder.DropIndex(name: "IX_UsageLog_Date", table: "UsageLog");
    }
}
```

**Note:** The `SqlServer:Include` annotation for included columns may require EF Core 7.0+. For earlier versions, use raw SQL in the migration.

### Index-to-Query Mapping

| Index | Supports | Query Pattern |
|-------|----------|---------------|
| `IX_UsageLog_UsageId` | Index page, IdLog, user hit filter subquery | `GROUP BY UsageId`, `WHERE UsageId = @id` |
| `IX_UsageLog_Page` | Pages view, PageLog | `GROUP BY Page`, `WHERE Page LIKE '/song/details/%'` |
| `IX_UsageLog_UserName` | UserLog | `WHERE UserName = @user ORDER BY Id DESC` |
| `IX_UsageLog_Date` | DayLog, the window's date filter | `WHERE Date >= @from AND Date < @to ORDER BY Id DESC` |

## Key insights

### Bot Traffic Patterns

- URLs like `/song/album`, `/song/index`, `/song/artist` without parameters are typically bot probes (these URLs generate errors for real users)
- High hit count with `Hits == UniqueUsers` indicates bot traffic (each bot hits once)
- Filtering by "Multi-Hit Users" + "Exclude Bots" reveals real engaged users

### Useful Filter Combinations

| Analysis Goal | Page Type | URL Mode | User Filter | Bot Filter |
|---------------|-----------|----------|-------------|------------|
| Real user landing pages | Other | Base URL | Single-Hit | Exclude Bots |
| Popular pages (engaged users) | Other | Base URL | Multi-Hit | Exclude Bots |
| Most viewed songs | Songs | Base URL | Multi-Hit | Exclude Bots |
| Bot crawling patterns | All | Full URL | All | Bots Only |
