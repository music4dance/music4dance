# Build the Searches Query-Hash Index by Hand

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-25 (run on `music4dance_test` and `music4dance_db`; see [Run log](#run-log))
**Code:** `m4dModels/Migrations/20261224220807_SearchesQueryHash.cs`, `m4dModels/Search.cs`,
`m4d/Services/SongSearch.cs` (`LogSearch`)

## When to use

Once, around the first production deploy that contains migration
`20261224220807_SearchesQueryHash` (part 2 of [#504](https://github.com/music4dance/music4dance/issues/504)):
build the column and index before the deploy.

**Done in production on 2026-12-25.** Keep this for a database that's missing the index and too busy
for the startup migration to build it, and for the rollback.

That migration adds `Searches.QueryHash`, a non-persisted computed SHA-256 of `UPPER(Query)`, and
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

**Case.** The old lookup compared `Query` under the database's case-insensitive collation, so
`v2-advanced-X` and `v2-Advanced-X` shared one row. The hash keeps that: it's taken over
`UPPER(Query)`, and the lookup uppercases and hashes the incoming query in SQL the same way. So the
existing rows need no cleanup, and a search that differs only in case still finds its row.

Test and local databases don't need the hand build: the migration builds the index at startup
there. It's built online on Azure SQL and offline on LocalDB, which is Express and refuses
`ONLINE = ON`.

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
   - Search again with the same filter cased differently (for example, the search text in
     capitals). The newest row's `Count` goes up instead of a new row appearing.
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
       ALTER TABLE dbo.Searches ADD QueryHash AS CAST(HASHBYTES('SHA2_256', UPPER([Query])) AS binary(32));
   ```

   ```sql
   -- 2. Online: inserts and updates carry on while it builds. It reads the table once (about
   --    447,000 rows, 145 MB): 85 s on production, with DTU at 90-100% for the duration.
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

## Verification

Right after step 3:

```sql
SELECT c.name, c.is_persisted, i.name AS index_name
FROM sys.computed_columns c
LEFT JOIN sys.indexes i ON i.object_id = c.object_id
    AND i.name = 'IX_Searches_QueryHash_ApplicationUserId'
WHERE c.object_id = OBJECT_ID('dbo.Searches') AND c.name = 'QueryHash';
-- one row: QueryHash, 0, IX_Searches_QueryHash_ApplicationUserId

SELECT COUNT(*) FROM (SELECT 1 AS x FROM dbo.Searches   -- searches with more than one row
                      GROUP BY QueryHash, ApplicationUserId HAVING COUNT(*) > 1) d;
-- 0 expected (it was 0 on a copy of production). A few would do no harm: the lookup takes one of
-- the rows, and the others stop counting
```

An hour or more after the production deploy:

- **Query Store.** The new lookup
  (`... WHERE [s].[QueryHash] = CAST(HASHBYTES('SHA2_256', UPPER(@query)) AS binary(32)) ...`)
  should average about a millisecond and a few logical reads. The old one
  (`... [s].[ApplicationUserId] ... AND [s].[Query] = @filterString` with no `QueryHash`) should
  stop appearing. Before (the 24 hours to the deploy): 3,183 runs, 3.1 s and about 9,500 logical
  reads each, 1,290 CPU-seconds in all.
- **DTU** for `music4dance_db` should fall to low single digits on average, and the 100% spikes
  should stop. Before: hourly averages up to 48%, and 100% at some point in 12 of the 24 hours.
- **`/UsageLog`** loads with the default 30-day window. It failed at the 60 s timeout on
  2026-12-24, waiting for CPU.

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

## Run log

| When (UTC) | Database | What happened |
| --- | --- | --- |
| 2026-12-24 | `music4dance_test` | Built by hand (281,921 rows): column 39 ms, index 13 s. Then deployed; checks in step 1 passed. |
| 2026-12-25 01:21 | `music4dance_db` | Built by hand (447,076 rows) at DTU near 0%: column 48 ms, index 85 s, during which DTU ran at 90-100%. 0 duplicate groups. |
| 2026-12-25 01:34 | `music4dance_db` | Deployed; the migration recorded itself. A search repeated in capitals raised the existing row's `Count` instead of adding a row. The old lookup last ran at 01:31. |
| pending | `music4dance_db` | The hour-after checks (Query Store, DTU, `/UsageLog`). Traffic was too light on the night of the deploy to show anything. |
