# Archive the Usage Log to Blob Storage

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-25 (run on production; see [Run log](#run-log))
**Code:** `scripts/usage-log-export.cs`, `m4d/Utilities/UsageLogTsv.cs` (the format)

## When to use

Once, for step 2 of the usage-log scaling plan ("backfill"; done 2026-12-25, see
[usage-tracking § What the history holds](../observability/usage-tracking.md#what-the-history-holds)): copy every `UsageLog` row in production to the `usage-logs` container in
`m4dlogs` before step 3 deletes the old ones from the database. The export reads a
point-in-time copy of the database, so production's S0 does none of the work.

Use the same script for any later one-off export, such as a slice for local analysis, until
the nightly export (step 4) replaces it.

**Done on 2026-12-25:** `usage-logs/archive/` holds every row up to `Id` 5,384,553, the
archive's watermark.

## Prerequisites / access

- `az login` as for [read-production-logs](read-production-logs.md), with an account that is
  in the `sql-admins` group (the SQL server's Entra admin). A token issued before you joined the
  group doesn't carry it, and SQL refuses it with "Login failed for user
  '\<token-identified principal\>'". `az` caches tokens for about an hour, so wait or sign in
  again.
- **Storage Blob Data Contributor** on `m4dlogs` (resource group `m4d-Web`), for the upload.
  Reading the logs needs only Reader, so check before you start:
  `az role assignment list --assignee <your object id> --all -o table`.
- The .NET 10 SDK. The script is a file-based app: `dotnet run` fetches its one package.
- A firewall rule on server `n8a541qjnq` for your IP (the same as for any direct SQL access).
- About 400 MB of free disk for the files (318 MB for test's 5.25 million rows).

## Steps

1. **Restore a point-in-time copy** of `music4dance_db` as a serverless General Purpose
   database. This doesn't touch production. The command waits until the copy is online: 10
   minutes for a copy of `music4dance_test`, and likely longer for production's 4.3 GB. The copy is billed per vCore-second while it runs and pauses itself after an hour
   idle, so it costs about a dollar for the evening it exists.

   ```bash
   az sql db restore -g m4d-sql -s n8a541qjnq -n music4dance_db \
     --dest-name music4dance_usage_copy \
     --time "$(date -u -d '-10 minutes' +%Y-%m-%dT%H:%M:%SZ)" \
     --edition GeneralPurpose --compute-model Serverless --family Gen5 --capacity 2 \
     --auto-pause-delay 60 --backup-storage-redundancy Local
   ```

   In Git Bash, prefix `az` commands that take resource IDs with `MSYS_NO_PATHCONV=1`.
2. **Export** from the copy into `local/logs/usage/archive/`, where the Mac mini's files and the
   local loader will look (plan step 4):

   ```bash
   dotnet run scripts/usage-log-export.cs -- \
     --server n8a541qjnq --database music4dance_usage_copy --out local/logs/usage/archive
   ```

   It writes one `usage-<yyyy-MM>-<firstId>-<lastId>.tsv.gz` per month, then checks the files
   against the copy and ends with `OK` (exit code 0) or `FAILED` (1). What it checks is in the
   script's header comment. Don't go on unless it says `OK`. To check again later without
   exporting, add `--verify-only`. Record the last file's `lastId`: it's the archive's
   watermark, and step 3's purge never deletes past it.
3. **Upload** to container `usage-logs`, folder `archive/`, in the Cool tier:

   ```bash
   az storage container create --account-name m4dlogs -n usage-logs --auth-mode login
   az storage blob upload-batch --account-name m4dlogs --auth-mode login \
     -d usage-logs --destination-path archive -s local/logs/usage/archive \
     --pattern "usage-*.tsv.gz" --tier Cool
   ```

   `m4dlogs` has a lifecycle rule that deletes logs after 30 days, but only under the three log
   containers' prefixes. Don't add `usage-logs` to it: the archive is kept indefinitely.
4. **Check the upload.** Every blob's MD5, which `upload-batch` stores, matches its local
   file's. No output from `diff` means they all match:

   ```bash
   az storage blob list --account-name m4dlogs --auth-mode login -c usage-logs --prefix archive/ \
     --num-results 1000 --query "[].[name, properties.contentSettings.contentMd5]" -o tsv \
     | sed 's#^archive/##' | tr -d '\r' | sort > remote-md5.txt
   (cd local/logs/usage/archive && for f in usage-*.tsv.gz; do
      printf '%s\t%s\n' "$f" "$(openssl dgst -md5 -binary "$f" | base64)"; done) | sort > local-md5.txt
   diff local-md5.txt remote-md5.txt
   ```

5. **Delete the copy:**

   ```bash
   az sql db delete -g m4d-sql -s n8a541qjnq -n music4dance_usage_copy --yes
   ```

6. Add a line to the [Run log](#run-log).

## The files

- Format: what [UsageLogTsv](../../m4d/Utilities/UsageLogTsv.cs) reads, gzip-compressed. UTF-8, a
  header row of the `UsageLog` property names, tab-separated, no quoting. `Id` is kept, so a
  later load can keep production's ids.
- Tabs, carriage returns and newlines in values become spaces. **A null becomes an empty
  field**, because the format has no way to tell them apart. In `UsageLog` only an anonymous
  row's `UserName` is normally null.
- `Date` is in round-trip format (`2026-12-24T01:05:48.3670000+00:00`).
- One file per calendar month (UTC) of `Date`, each a contiguous `Id` range. `Date` is the
  browser's clock, and an anonymous visitor's queue can wait days before it's sent, so the split
  can't be exact. A month's file starts at the first run of 100 rows in a row that are all dated
  later than the current month. A late row from an earlier month stays in whichever file it
  arrives in.
- The admin loaders on Backup & Restore read plain TSV and discard `Id`, so to load one now,
  unzip it first (`gzip -dk`). Plan step 4 adds a loader that reads these files directly and
  keeps `Id`.

## Rollback

Nothing here changes production. If something goes wrong, delete what was made and start
again: the copy (step 5), and the local files and blobs.

```bash
az storage blob delete-batch --account-name m4dlogs --auth-mode login -s usage-logs --pattern "archive/*"
```

## Run log

| When (UTC) | Source | Rows | Files | Time | Notes |
| --- | --- | ---: | ---: | --- | --- |
| 2026-12-25 | `music4dance_test` (rehearsal; its copy of production's rows ends in May 2026) | 5,251,057 | 34 (318 MB) | export 2:37, checks 3:10 | `OK`. Export only, run from a laptop straight against the serverless test database. |
| 2026-12-25 19:32 | Point-in-time copy of `music4dance_test` (full rehearsal of steps 1 to 5) | 5,251,057 | 34 (317 MB) | restore 10:16, export and checks 3:52, upload 0:09 | `OK`; all 34 MD5s matched. Uploaded to a throwaway `usage-logs-test` container, deleted along with the copy. |
| 2026-12-25 20:16 | Point-in-time copy of `music4dance_db` (restored to 20:06) | 5,350,871 | 34 (320 MB) | restore 7:12, export and checks 3:22, upload 0:09 | `OK`; all 34 MD5s matched; copy deleted 20:28. **Watermark: `Id` 5,384,553.** |
