# Purge Archived Rows from the Usage Log

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-25 (run on `music4dance_test` and `music4dance_db`; see [Run log](#run-log))
**Code:** `scripts/usage-log-purge.cs`, `m4dModels/Migrations/20261225212736_UsageLogDate.cs`

## When to use

Once, for step 3 of the usage-log scaling plan (done 2026-12-25; the plan is folded into
[usage-tracking](../observability/usage-tracking.md)):
delete the production `UsageLog` rows older than the 13-month retention, now that
[usage-log-archive](usage-log-archive.md) has copied them to blob storage. Then tidy the indexes
and build `IX_UsageLog_Date` by hand, before the deploy whose startup migration would otherwise
try to build it.

After that, the nightly export (plan step 5) keeps the table trimmed, and this is only for
catching up by hand, such as after a long outage of the export.

## Prerequisites / access

- The rows to delete are in the archive: the local folder `local/logs/usage/archive/` that the
  export wrote and the upload was checked against. The script reads only the file names in it.
- `az login` with an account in the `sql-admins` group, as for
  [usage-log-archive](usage-log-archive.md#prerequisites--access).
- The .NET 10 SDK, and a firewall rule on `n8a541qjnq` for your IP.

## Steps

1. **Pick the cutoff.** It has to be the first `Id` of an archive file, and the script refuses
   anything else. For 13 months' retention, take the first file of the month 13 or more months
   back: on 2026-12-25 that was `usage-2025-11-2616152-3047635.tsv.gz`, so `--before-id 2616152`
   deleted all of March 2024 to October 2025.
2. **Pick a quiet stretch,** as for the [Searches index](searches-query-hash-index.md#steps):
   DTU under about 20% on the 1-minute chart. The S0 runs out of data IO well before CPU.
3. **Drop the `UsageId` index for the length of the purge.** Its keys are random, so every
   deleted row costs a page read from a different part of it, and the S0 manages only about 100
   of those a second: on production a 5,000-row batch took over 45 s with data IO at 100%, which
   would have meant about 6 hours of saturated IO. Without it, the deletes touch only the
   clustered index and the small `UserName` index, both in order. The only reader is the admin
   usage page's lookup of one visitor (`UsageLogController`), which is slow until step 5.

   ```sql
   SET LOCK_TIMEOUT 15000;
   DROP INDEX IF EXISTS IX_UsageLog_UsageId ON dbo.UsageLog;
   ```

4. **Dry run, then the purge:**

   ```bash
   dotnet run scripts/usage-log-purge.cs -- --server n8a541qjnq --database music4dance_db \
     --archive local/logs/usage/archive --before-id 2616152 --dry-run
   dotnet run scripts/usage-log-purge.cs -- --server n8a541qjnq --database music4dance_db \
     --archive local/logs/usage/archive --before-id 2616152
   ```

   It deletes 5,000 `Id`s a batch and waits whenever the last 15 seconds of CPU, data IO or log
   write are over 50% (`--max-percent`). Ctrl+C stops it after the current batch, and rerunning
   carries on. It ends with the lowest `Id` left, which should be the cutoff.
5. **Build the `UsageId` index again, and `IX_UsageLog_Date`,** online. The new `UsageId` index
   is compact: kept through a purge, it was 99% fragmented on test and a rebuild took it from 789
   to 272 MB. The clustered index loses rows only from its low end and the `UserName` index
   barely fragments, so neither needs a rebuild (check with the first query under
   [Verification](#verification)). The Date index is built here so the startup migration finds
   it and only records itself.

   ```sql
   SET LOCK_TIMEOUT 15000;
   IF NOT EXISTS (SELECT 1 FROM sys.indexes
                  WHERE name = 'IX_UsageLog_UsageId' AND object_id = OBJECT_ID('dbo.UsageLog'))
       CREATE NONCLUSTERED INDEX IX_UsageLog_UsageId ON dbo.UsageLog (UsageId) WITH (ONLINE = ON);
   IF NOT EXISTS (SELECT 1 FROM sys.indexes
                  WHERE name = 'IX_UsageLog_Date' AND object_id = OBJECT_ID('dbo.UsageLog'))
       CREATE NONCLUSTERED INDEX IX_UsageLog_Date ON dbo.UsageLog (Date) WITH (ONLINE = ON);
   ```

   Run steps 3 and 5 as for the Searches index: the Azure portal's Query editor, or the
   PowerShell snippet in [searches-query-hash-index § Steps](searches-query-hash-index.md#steps)
   with a `CommandTimeout` of an hour. Each reads a whole index, so DTU sits at 100% while it
   runs; the site keeps working, more slowly.
   Then run `UPDATE STATISTICS dbo.UsageLog;` the same way. Without it the first admin query
   after the purge has to rebuild the stale statistics, and can time out every time (it did on
   2026-12-27). The nightly trim does this itself.
6. **Merge the migration's PR and deploy.** The app log shows
   `Applying migration '20261225212736_UsageLogDate'` with no error. Build the index on
   `music4dance_test` the same way before deploying there, or its startup migration builds it
   with the 60 s timeout.
7. Add a line to the [Run log](#run-log).

## Verification

Cheap queries only. A `COUNT(*)` or a scan of `Date` reads the whole table, which on the S0 holds
data IO at 100% for over 10 minutes.

```sql
-- Fragmentation and size of each index (LIMITED reads only the upper levels)
SELECT i.name, s.page_count, CAST(s.avg_fragmentation_in_percent AS decimal(5,1)) AS frag_pct
FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID('dbo.UsageLog'), NULL, NULL, 'LIMITED') s
JOIN sys.indexes i ON i.object_id = s.object_id AND i.index_id = s.index_id;

-- Rows and space, from the catalog
SELECT i.name, SUM(ps.row_count) AS rows, SUM(ps.used_page_count) * 8 / 1024 AS used_mb
FROM sys.indexes i JOIN sys.dm_db_partition_stats ps
  ON ps.object_id = i.object_id AND ps.index_id = i.index_id
WHERE i.object_id = OBJECT_ID('dbo.UsageLog') GROUP BY i.name;

SELECT MIN(Id) FROM dbo.UsageLog;   -- the cutoff
```

Then `/UsageLog` loads with its default window.

Don't shrink the database file: the S0's price includes the space, and shrinking fragments the
indexes again (see the plan).

## Rollback

If you stop partway, run step 5 anyway, so the admin usage page has its `UsageId` index back;
the purge can carry on later without it or with it (slowly).

The deleted rows are in `usage-logs/archive/`. Nothing reads them from the database any more
except the admin usage pages, which show the last 13 months. To bring a month back for analysis,
load its file locally ([analyze-usage-logs](analyze-usage-logs.md)) rather than into production.

`IX_UsageLog_Date` can be dropped at any time before the deploy
(`DROP INDEX IF EXISTS IX_UsageLog_Date ON dbo.UsageLog`). After it, leave it: the migration
records it.

## Run log

| When (UTC) | Database | Rows deleted | Time | Notes |
| --- | --- | ---: | --- | --- |
| 2026-12-25 21:26 | `music4dance_test` (serverless) | 2,598,665 (Id < 2,616,152) | purge 48:12 (22 min of it waiting), rebuild 3:16, Date index 1:45 | Matches the archive files' count. Afterwards: clustered 1,428 MB, 0.5% fragmented; `UsageId` 99% fragmented, 789 to 272 MB; `UserName` 72 MB, 3%; Date index 100 MB. Both nonclustered indexes rebuilt, with the `UsageId` index kept through the purge; only `UsageId` needed the rebuild. |
| 2026-12-25 22:20 | `music4dance_db` (S0), first attempt | 0 | stopped after 1 min | With the `UsageId` index in place, the first batch took over 45 s at 100% data IO, waiting on page reads. Stopped; the batch rolled back (lowest `Id` still 1). Hence step 3. |
| 2026-12-25 22:45 | `music4dance_db` (S0) | 2,598,665 (Id < 2,616,152) | purge 1:11:27 (36 min of it waiting; 3.6 s a batch), `UsageId` index 19:25, Date index 11:29 | `UsageId` index dropped first (step 3). Afterwards: clustered 1,488 MB, 0.6% fragmented; `UsageId` 282 MB (was 819); `UserName` 76 MB (was 147), 5.4%; Date index 104 MB. `UsageLog` 3.9 to 1.95 GB; 2,752,260 rows left. Site up throughout. Test already had both indexes from its rehearsal. |
