# Build the Searches Query-Hash Index by Hand

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-24 (against LocalDB; the production steps are written from the measurements in #504)
**Code:** `m4dModels/Migrations/20261224220807_SearchesQueryHash.cs`, `m4dModels/Search.cs`,
`m4d/Services/SongSearch.cs` (`LogSearch`), `scripts/searches-merge-action-case.sql`

## When to use

Once, around the first production deploy that contains migration
`20261224220807_SearchesQueryHash` (part 2 of [#504](https://github.com/music4dance/music4dance/issues/504)):
build the column and index before the deploy, and clean up the existing rows right after it.

That migration adds `Searches.QueryHash`, a non-persisted computed SHA-256 of `Query`, and
`IX_Searches_QueryHash_ApplicationUserId`. Before it, every logged search looked up its row by
`Query` (`nvarchar(max)`, which can't be indexed), so each lookup scanned the whole table. In
the week to 2026-12-22 that scan was 99.9% of the production database's CPU. Skipping crawlers'
searches (#506) halved the number of lookups, but each one still scans. On 2026-12-24 the scans
held DTU at 100% long enough to starve the admin `/UsageLog` page past its 60 s timeout. See
[saved-searches](../search/saved-searches.md#how-searches-are-logged) for the lookup itself.

The app runs migrations at startup with a **60 s command timeout**. An index build on a busy
S0 can take longer than that, and a failed startup migration leaves the app on the old schema
(see [data-layer § Migrations](../infrastructure/data-layer.md#migrations)). So build both
objects by hand first. The migration checks for each one, so at startup it only records itself in
`__EFMigrationsHistory`.

**The cleanup.** The old lookup compared `Query` under the database's case-insensitive collation,
so `v2-advanced-X` and `v2-Advanced-X` shared one row, spelled whichever way came first. The new
lookup seeks a case-sensitive hash, and `SongFilter.Normalize` now always writes `Advanced`. So
without the cleanup, the next visit to a row stored as `advanced` inserts a second row: My
Searches lists the search twice, and the old row's count stops growing.
`scripts/searches-merge-action-case.sql` rewrites those rows' action to `Advanced` and merges any
duplicates. On a copy of production (437,761 rows) the action was the only cell that differed only
in case: 16,401 rows, about 72,600 visits. It runs by hand, not in the migration, for the same
reason as the index: a rewrite of about 20,000 rows on a busy S0 could exceed the startup
timeout. It runs after the deploy so that it also merges the duplicates the new code inserts
before it runs, and so that the old code can't insert a new `advanced` row after it.

Test and local databases don't need the hand build: the migration builds the index at startup
there. It's built online on Azure SQL and offline on LocalDB, which is Express and refuses
`ONLINE = ON`. Run the cleanup there whenever you like; it's idempotent. A local database
reloaded from a production backup taken after step 5 is already clean.

## Prerequisites / access

- An Entra account that is an admin (or `db_ddladmin`) on `music4dance_db`, on server
  `n8a541qjnq` (resource group `m4d-sql`). `az login` as for
  [read-production-logs](read-production-logs.md).
- A way to run T-SQL with **`QUOTED_IDENTIFIER ON`**. SQL Server refuses to build, or write to,
  an index on a computed column under any other setting (Msg 1934). Any of these works:
  - The Azure portal's **Query editor** on `music4dance_db`, signed in with Entra. It runs with
    the right settings. Run the two statements below as two separate runs, because it doesn't
    take `GO`.
  - The PowerShell snippet in step 3. SqlClient's defaults are right.
  - `sqlcmd` **with `-I`**. Without it, the ODBC `sqlcmd` turns `QUOTED_IDENTIFIER` off.
- The PR with the migration is ready to merge, and it's been deployed to `test` (step 1).

## Steps

1. **Deploy the branch to `test`** ([deploy](deploy.md), Target Environment `test`). The startup
   migration builds both objects on `music4dance_test` the ordinary way, inside EF's migration
   transaction, with `ONLINE = ON`. Then:
   - The app log shows `Applying migration '20261224220807_SearchesQueryHash'` and no error.
   - Run two or three song searches on test, then confirm they were written. In the test
     database, `SELECT TOP 5 Id, Count, Modified, QueryHash FROM dbo.Searches ORDER BY Modified DESC`
     should show this minute's rows with a non-null `QueryHash`.
   - Rehearse step 5 on `music4dance_test`: run `scripts/searches-merge-action-case.sql`, then run
     it again. The second run reports `0 0 0`.
2. **Pick a quiet moment.** Open the `music4dance_db` **DTU percentage** chart (1-minute grain)
   and wait for a stretch under about 20%. The load comes in crawler bursts, not by time of day.
   From 2026-12-23 to 2026-12-24, 22:00 to 24:00 UTC (2 to 4 PM Pacific) averaged under 2%.
3. **Add the column, then build the index.** Run each statement in order and wait for it to
   finish:

   ```sql
   -- 1. Metadata only: rewrites no rows. It needs a brief schema lock, which waits for any
   --    running Searches scan (about 4 s). The lock timeout makes it give up instead of
   --    queueing every search behind it; if it fails with Msg 1222, run it again.
   SET LOCK_TIMEOUT 15000;
   IF COL_LENGTH('dbo.Searches', 'QueryHash') IS NULL
       ALTER TABLE dbo.Searches ADD QueryHash AS CAST(HASHBYTES('SHA2_256', [Query]) AS binary(32));
   ```

   ```sql
   -- 2. Online: inserts and updates carry on while it builds. It reads the table once (about
   --    445,000 rows, 145 MB) and should take well under a minute.
   SET LOCK_TIMEOUT 15000;
   IF NOT EXISTS (SELECT 1 FROM sys.indexes
                  WHERE name = 'IX_Searches_QueryHash_ApplicationUserId'
                    AND object_id = OBJECT_ID('dbo.Searches'))
       CREATE NONCLUSTERED INDEX IX_Searches_QueryHash_ApplicationUserId
           ON dbo.Searches (QueryHash, ApplicationUserId) WITH (ONLINE = ON);
   ```

   From PowerShell, with the statements saved to files:

   ```powershell
   $token = az account get-access-token --resource https://database.windows.net/ --query accessToken -o tsv
   $cn = New-Object System.Data.SqlClient.SqlConnection(
       "Server=tcp:n8a541qjnq.database.windows.net,1433;Database=music4dance_db;Encrypt=True")
   $cn.AccessToken = $token
   $cn.Open()
   foreach ($file in 'add-column.sql', 'create-index.sql') {
       $cmd = $cn.CreateCommand(); $cmd.CommandTimeout = 600
       $cmd.CommandText = Get-Content -Raw $file
       [void]$cmd.ExecuteNonQuery(); "done: $file"
   }
   $cn.Close()
   ```

   The app keeps running the old code in the meantime. Its lookup doesn't read `QueryHash` and
   names its columns, so it's unaffected. Its inserts and updates maintain the new index.
4. **Check both exist** (the next section's first query), then **merge the PR and deploy
   production**. The app log should show the migration applying with no error, and
   `__EFMigrationsHistory` gains `20261224220807_SearchesQueryHash`.
5. **Right after the deploy, run the cleanup**: `scripts/searches-merge-action-case.sql` against
   `music4dance_db`, the same way as step 3 (one file; it's a single batch, so it needs no `GO`).
   It prints three counts: rows rewritten (about 20,000 the first time), rows kept after a merge,
   and duplicate rows deleted (the visits made between the deploy and now). The rewrite goes in
   batches of 2,000, each its own transaction; the merge is one transaction. It took 4 s on
   LocalDB; allow a few minutes on the S0, and pick a quiet moment as in step 2. If it stops
   partway (a lock timeout, Msg 1222), run it again: it picks up where it left off.

## Verification

Right after step 3:

```sql
SELECT c.name, c.is_persisted, i.name AS index_name
FROM sys.computed_columns c
LEFT JOIN sys.indexes i ON i.object_id = c.object_id
    AND i.name = 'IX_Searches_QueryHash_ApplicationUserId'
WHERE c.object_id = OBJECT_ID('dbo.Searches') AND c.name = 'QueryHash';
-- one row: QueryHash, 0, IX_Searches_QueryHash_ApplicationUserId
```

An hour or more after the production deploy:

- **Query Store.** The new lookup (`... WHERE [s].[QueryHash] = @hash AND ...`) should average
  about a millisecond and a few logical reads. The old one (`... [s].[ApplicationUserId] ... AND
  [s].[Query] = @filterString` with no `QueryHash`) should stop appearing. Before: about 3.5 s
  and about 10,500 logical reads per run, roughly 2,000 runs per 6 hours.
- **DTU** for `music4dance_db` should fall to low single digits on average, and the 100% spikes
  should stop.
- **`/UsageLog`** loads with the default 30-day window. It failed at the 60 s timeout on
  2026-12-24, waiting for CPU.

After step 5, running the script again reports `0 0 0`. To check it directly, both of these
return 0:

```sql
SELECT COUNT(*) FROM dbo.Searches            -- rows still spelling the action another way
WHERE (Query LIKE N'v2-advanced-%' AND SUBSTRING(Query, 4, 8) COLLATE Latin1_General_100_BIN2 <> N'Advanced')
   OR (Query LIKE N'advanced-%' AND LEFT(Query, 8) COLLATE Latin1_General_100_BIN2 <> N'Advanced');

SELECT COUNT(*) FROM (SELECT 1 AS x FROM dbo.Searches   -- searches with more than one row
                      GROUP BY QueryHash, ApplicationUserId HAVING COUNT(*) > 1) d;
```

## Rollback

- **Before the deploy:** drop what step 3 added. Nothing uses it yet.

  ```sql
  DROP INDEX IF EXISTS IX_Searches_QueryHash_ApplicationUserId ON dbo.Searches;
  IF COL_LENGTH('dbo.Searches', 'QueryHash') IS NOT NULL
      ALTER TABLE dbo.Searches DROP COLUMN QueryHash;
  ```

- **After the deploy:** redeploy the previous build ([deploy § Rollback](deploy.md#rollback)).
  The old code works with the column and index in place, so leave them. Drop them only if you
  also mean to remove the migration, and only once that code is gone. The new code selects
  `QueryHash`, so it fails without the column.
- **The cleanup** changes data, and there's no script to undo it. It's also harmless to the old
  code, which matches case-insensitively and finds the rewritten rows. If the merge itself went
  wrong, restore `Searches` from a point-in-time copy of the database taken before step 5.
