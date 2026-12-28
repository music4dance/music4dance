# Search Index Breaking Migration

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-11-30

## When to use

You need a change to the Azure AI Search schema that the current index can't serve: new or
renamed fields, or changed field types or analyzers. Changes that don't alter the schema don't need
this. The concepts (`CodeVersion` / `ConfigVersion`, `SongIndexNext`, naming) are in
[search-index-versioning](../search/search-index-versioning.md). Below, N is the current
`CodeVersion` and N+1 is the new schema.

## Prerequisites / access

- `siteAdmin` (to run `/Admin/SearchIndex/Update`, `Clone` and `SetActive`, including the rollback
  below), and Azure AI Search access (to provision and delete indexes).
- Enough Search capacity for two full indexes at once.
- For the partner API's alias: Owner (or User Access Administrator) on the Search service, to
  grant its identity a role on the new index, and the Azure CLI signed in.

## Steps: developing the change

1. **Define the new schema in `SongIndexNext`.** It must keep `IsNext => true`, because every
   operation picks the versioned index name from `IsNext`. Override `BuildIndex()` and anything
   else that differs. Leave `SongIndex` emitting schema N.
2. **Add filter differences to `SongFilterNext`**, if OData expressions change. Always obtain
   filters through `SearchService.GetSongFilter()`, never `new SongFilter(...)`.
3. **Add compatibility shims, tagged `// TODOIDX:`,** wherever running code must handle both
   schemas, guarding on `SongIndex.IsNext`.
4. **Add the N+1 index entries** (`SongIndexProd-N+1`, `SongIndexTest-N+1`) to `appsettings.json`.
   **Don't bump `CodeVersion` yet.** Cutover works by setting `ConfigVersion = CodeVersion + 1`.
5. **Test with the `m4d-next` profile**, with `SEARCHINDEXVERSION` set to N+1. Create and populate
   `songs-test-N+1` via **Update … → …** on **Admin → Search Index** on test, or with **Clone
   from active** then **Make active** on the same page (`Clone`, `SetActive`).
   Then point the test partner API at it, which also rehearses the production step:
   `./m4d-api/infra/repoint-alias.ps1 -Environment test -Index songs-test-N+1`, and run a lookup
   against `m4d-api-test` (see [add-a-partner](add-a-partner.md)).
6. **Provision `songs-prod-N+1`** in Azure (it can be empty). Merge, and deploy to production with
   `SEARCHINDEXVERSION` = N, unchanged, so schema N stays live. Verify the deployment is healthy.

## Steps: production cutover

1. On **Admin → Search Index** (`/Admin/SearchIndex`), confirm the current index is active and
   the next-version index is configured but not live: the page offers **Update
   SongIndexProd → songs-prod-N+1** only then.
2. Click that button (`POST /Admin/SearchIndex/Update`). This calls `DanceMusicCoreService.UpdateIndex`, which:
   1. posts a site-wide "upgrading infrastructure" banner
   2. resets `songs-prod-N+1` (`SongIndexNext.ResetIndex()`)
   3. streams every song from the current index with `BackupIndexStreamingAsync()` and uploads
      them (see [index-backup-streaming](../search/index-backup-streaming.md))
   4. calls `RedirectToUpdate()` (`ConfigVersion = CodeVersion + 1`, so `NextVersion = true`)
   5. reloads dance stats and clears the banner

   This switch is in memory, and the app is single-instance (see
   [hosting-and-identity](../infrastructure/hosting-and-identity.md)). A restart reverts to
   `SEARCHINDEXVERSION`, so finish step 4 before the next deploy or restart.
3. **Verify:** spot-check search, dance pages and tag filters. The Diagnostics Overview
   (`/Admin/Diagnostics`) and Search Index (`/Admin/SearchIndex`) should show `songs-prod-N+1`
   active. Check that any new fields appear in diagnostics queries.
4. **Repoint the partner API:**
   `./m4d-api/infra/repoint-alias.ps1 -Environment prod -Index songs-prod-N+1`. The API reads
   through the alias `songs-api-prod`, not the web app's config, so until this runs it keeps
   serving `songs-prod-N`. The script grants the function's identity Search Index Data Reader on
   the new index, waits for the role to propagate, then repoints the alias and checks
   `https://api.music4dance.net/v1/health`. In the other order the API returns 503 until the
   role arrives. See [partner-api](../infrastructure/partner-api.md)
   § Index coupling.
5. **Make it permanent:** fold the `SongIndexNext` / `SongFilterNext` differences into the base
   classes, bump `CodeVersion` to N+1, and set `SEARCHINDEXVERSION` = N+1 in `.github/workflows/deploy.yaml` (and
   `azure-pipelines.yml`, while it exists).
   Then deploy.
6. **Clean up**, in a follow-up PR once the cutover is stable: remove the `TODOIDX` shims, delete
   the `-N` entries from `appsettings.json`, and delete the old indexes in Azure. Search refuses
   to delete an index an alias still points at, so if a delete fails, check that both
   `songs-api-test` and `songs-api-prod` were repointed.

## Verification

Search and dance pages work, `/Admin/Diagnostics` shows the N+1 index, and after step 5 a restart
keeps it, with no `NextVersion` toggle needed. `https://api.music4dance.net/v1/health` returns
`ok`, and a partner lookup returns any new fields the API reads.

## Rollback

Before step 5, a restart switches straight back to the previous index with no redeploy (the
switch is in memory; `SEARCHINDEXVERSION` is still N), and dance stats reload on startup. **Make
active** on **Admin → Search Index** (`SetActive`) isn't a rollback for this: it changes which
index id is active, not the schema version, and it isn't offered on the active row. Fix the problem, then run **Update** (`/Admin/SearchIndex/Update`) again.

If the partner API was already repointed, point it back too. Its role on the old index is still
there, so it works at once:
`./m4d-api/infra/repoint-alias.ps1 -Environment prod -Index songs-prod-N -WaitMinutes 0`.
