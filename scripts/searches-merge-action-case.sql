-- One-time cleanup for #504 part 2 (migration 20261224220807_SearchesQueryHash).
-- Run it right after the production deploy. See architecture/runbooks/searches-query-hash-index.md.
--
-- Before the migration, LogSearch matched Searches.Query under the database's case-insensitive
-- collation, so "v2-advanced-X" and "v2-Advanced-X" shared one row, under whichever spelling came
-- first. Now it seeks a case-sensitive hash, and SongFilter.Normalize always writes "Advanced".
-- Without this cleanup, the next visit to a row stored as "advanced" would insert a second row,
-- and My Searches would list that search twice.
--
-- 1. Rewrite the action cell of every row that spells "advanced" in another case, in batches.
-- 2. Merge rows that are now exact duplicates (same QueryHash and ApplicationUserId): add up Count,
--    keep the earliest Created, the latest Modified and that row's MostRecentPage, and keep the
--    lowest Id. Duplicates come from step 1 meeting a row that the deployed code inserted for the
--    same search, or from two inserts that raced.
--
-- Safe to run again: a second run finds nothing to change. It needs the QueryHash column and its
-- index, and QUOTED_IDENTIFIER ON (sqlcmd -I; the portal Query editor and SqlClient have it on).
-- A single batch, so SqlClient can run it whole (no GO).

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;

DECLARE @rewritten int = 0, @batch int = 1, @merged int = 0, @deleted int = 0;

-- 1. Rewrite. Query is nvarchar(max) under a case-insensitive collation, so LIKE finds every
--    casing and the BIN2 comparison leaves out rows that are already right. One scan of the table.
DROP TABLE IF EXISTS #fix;
SELECT Id,
       CASE WHEN Query LIKE N'v2-advanced-%' THEN STUFF(Query, 4, 8, N'Advanced')
            ELSE STUFF(Query, 1, 8, N'Advanced') END AS NewQuery
INTO #fix
FROM dbo.Searches
WHERE (Query LIKE N'v2-advanced-%' AND SUBSTRING(Query, 4, 8) COLLATE Latin1_General_100_BIN2 <> N'Advanced')
   OR (Query LIKE N'advanced-%' AND LEFT(Query, 8) COLLATE Latin1_General_100_BIN2 <> N'Advanced');

CREATE CLUSTERED INDEX IX_fix ON #fix (Id);

WHILE @batch > 0
BEGIN
    UPDATE TOP (2000) s
    SET Query = f.NewQuery
    FROM dbo.Searches s
    JOIN #fix f ON f.Id = s.Id
    WHERE s.Query COLLATE Latin1_General_100_BIN2 <> f.NewQuery;

    SET @batch = @@ROWCOUNT;
    SET @rewritten += @batch;
END

-- 2. Merge exact duplicates. Reads the QueryHash index once. In one transaction, so a failure
--    can't leave a count added to the kept row while the duplicate is still there.
DROP TABLE IF EXISTS #dup;
SELECT s.Id, s.Count, s.Created, s.Modified, s.MostRecentPage, s.Name, s.Favorite,
       MIN(s.Id) OVER (PARTITION BY s.QueryHash, s.ApplicationUserId) AS KeepId,
       ROW_NUMBER() OVER (PARTITION BY s.QueryHash, s.ApplicationUserId ORDER BY s.Modified DESC, s.Id DESC) AS Latest
INTO #dup
FROM dbo.Searches s
JOIN (SELECT QueryHash, ApplicationUserId
      FROM dbo.Searches
      GROUP BY QueryHash, ApplicationUserId
      HAVING COUNT(*) > 1) g
  ON g.QueryHash = s.QueryHash
 AND (g.ApplicationUserId = s.ApplicationUserId OR (g.ApplicationUserId IS NULL AND s.ApplicationUserId IS NULL));

BEGIN TRANSACTION;

UPDATE k
SET Count = a.Count,
    Created = a.Created,
    Modified = a.Modified,
    MostRecentPage = latest.MostRecentPage,
    Name = COALESCE(k.Name, a.Name),
    Favorite = a.Favorite
FROM dbo.Searches k
JOIN (SELECT KeepId, SUM(Count) AS Count, MIN(Created) AS Created, MAX(Modified) AS Modified,
             NULLIF(MAX(COALESCE(Name, N'')), N'') AS Name, -- no "null eliminated" warning
             CAST(MAX(CAST(Favorite AS int)) AS bit) AS Favorite
      FROM #dup
      GROUP BY KeepId) a ON a.KeepId = k.Id
JOIN #dup latest ON latest.KeepId = k.Id AND latest.Latest = 1;
SET @merged = @@ROWCOUNT;

DELETE s
FROM dbo.Searches s
JOIN #dup d ON d.Id = s.Id
WHERE d.Id <> d.KeepId;
SET @deleted = @@ROWCOUNT;

COMMIT;

SELECT @rewritten AS rows_rewritten, @merged AS rows_kept_after_merge, @deleted AS duplicate_rows_deleted;
