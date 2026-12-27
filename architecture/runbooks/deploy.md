# Deploy to Test or Production

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-27 (against `azure-pipelines.yml` and `.github/workflows/deploy.yaml`)

## When to use

Shipping a build to `m4d-test` or `msc4dnc`. For how deployment modes, identity and health
checks work, see [hosting-and-identity](../infrastructure/hosting-and-identity.md); for where
deploys fit after PR checks and merge, see [ci-cd-and-release](../infrastructure/ci-cd-and-release.md).

## Prerequisites / access

- Run access on the Azure DevOps pipeline built from `azure-pipelines.yml`.
- The pipeline's `m4d-release` service connection needs Website Contributor (or equivalent) on
  the target app, so it can set app settings and the health check path. See
  [provision-app-service § 4.3](provision-app-service.md#43-grant-pipeline-service-principal-permissions-required-for-automated-configuration).
- If the release changes the search index schema, follow
  [search-index-breaking-migration](search-index-breaking-migration.md)
  **first**. `SEARCHINDEXVERSION` is fixed in the pipeline variables.

## Steps

### To the test site, from GitHub

The [Deploy workflow](../infrastructure/ci-cd-and-release.md#deploy) does the same as the Azure
pipeline below, for `m4d-test` only (framework-dependent, Run From Package on):

1. Actions → **Deploy** → **Run workflow**, from `main`. Leave **commit** empty for the head of
   `main`, or give a full SHA. A pull request's commit works, but read its code first: on
   `m4d-test` it can reach shared production resources. From a terminal:
   `gh workflow run deploy.yaml -f commit=<sha>`.
2. The **Build package** job builds and checks the zip with no Azure access; **Deploy to test**
   deploys it and runs the smoke test. A failed smoke test means the build is live and broken:
   roll back by running it again on the last good commit.

It needs no Azure DevOps access, only permission to run workflows in the repository.

### With the Azure pipeline (test or production)

1. Azure DevOps → Pipelines → the music4dance deploy pipeline → **Run pipeline**.
2. Choose the runtime parameters. Don't define pipeline *variables* with these names, because
   they won't be picked up.
   - **Target Environment**: `test` deploys to `m4d-test`; `production` deploys to `msc4dnc`.
   - **Deployment Mode**: `framework-dependent` (the default) or `self-contained`.
   - **Run From Package**: on (the default) mounts the package read-only instead of extracting
     it. Leave it on; turning it off is the rollback below.
3. Run. The pipeline does the rest:
   - builds the client and server, and stops if the client build left no
     `wwwroot/vclient/.vite/manifest.json`
   - publishes for `linux-x64`, and stops before touching the app if the package zip has no
     client build in it
   - sets `M4D_DATA_ROOT` and `WEBSITE_RUN_FROM_PACKAGE`, if they've changed
   - deploys
   - stops and starts the app, only if Run From Package was just switched on or off
   - sets `SELF_CONTAINED_DEPLOYMENT`, `ASPNETCORE_ENVIRONMENT`, `SEARCHINDEX`, `SEARCHINDEXVERSION`
     and `WEBSITES_CONTAINER_START_TIME_LIMIT`, plus the startup command
   - points the health check at `/health/ready`, if it isn't already
   - smoke-tests the new build on the app's own host name: waits until `/api/health` reports
     this run's commit in `build` (stamped at publish through `SourceRevisionId`), then requires
     a 200 from `/song/search/?dances=SWZ`, and fails the run if that hasn't happened within ten
     minutes. A failure there means the new build is live and broken: roll back (below).

   Switching modes needs no portal changes.

Deploy to `test` first and verify before running `production`.

An ordinary deploy has no downtime: the old container serves until the new one passes its
startup probe (confirmed on production 2026-11-04). A run that switches Run From Package on or
off takes the site down once, for between about 45 seconds and 4 minutes (see
[hosting-and-identity § Run From Package](../infrastructure/hosting-and-identity.md#run-from-package)).

## Verification

- `GET https://<app>/health/ready` returns `200 {"status":"ready"}`, and `GET https://<app>/api/health`
  reports the deployed commit in `build`.
- `GET https://<app>/api/health/report`, signed in with `siteAdmin`, shows no unexpected
  `Unavailable` services.
- Kudu → `/home/LogFiles/Application/`: the startup report ends `Overall Status: HEALTHY`, and
  the log shows `Production environment detected. Deployment mode: <mode>` and
  `App data root: /home/data/m4d`.
- With Run From Package on, `/home/data/SitePackages/packagename.txt` names the zip this run
  uploaded.
- Load a song search and a dance page. The home and dance pages can come from Cloudflare's cache
  for hours (on 2026-12-26 the home page answered 200 with `Age` over 14 hours while the app was
  down), so a song search, which bypasses the cache, is the one that proves the app is up.
- To run the read-only Playwright checks of the song list links against the deployed site:
  `cd e2e && M4D_SANDBOX_URL=https://www.music4dance.net yarn test song-links`.
- The app log shows `Archived N bundles as build <id>` after the start (or nothing, when the
  client didn't change and its folder already exists), and no `Couldn't archive this build's
  bundles`. The edge cache relies on it: see [edge-cache § After a deploy](edge-cache.md#after-a-deploy).

## Rollback

Re-run the pipeline on the previous good commit or branch with the same parameters.
Deployments are full-package, so this is the whole rollback. If the release included a search
index cutover, also follow that runbook's rollback section.

With Run From Package on, the last five packages stay in `/home/data/SitePackages`, named by
upload time, and `packagename.txt` names the one the app mounts. Pointing `packagename.txt` at an
earlier zip (Kudu → Debug console, or the VFS API) and restarting the app should bring that
build back without a pipeline run. This is the platform's documented mechanism but hasn't been
tried on production yet. A zip's contents are listed with `unzip -l`; a good one has
`wwwroot/vclient/.vite/manifest.json` and is about 63 MB (December 2026).

To go back to extracting into `wwwroot`, run with **Run From Package** off. Runtime data stays
in `/home/data/m4d`. A commit from before 2026-11-02 ignores `M4D_DATA_ROOT` and uses
`wwwroot/AppData` again.

## Troubleshooting

- **Every uncached page is a 503, and the container log shows the app exiting at startup with
  `The client build folder ... is missing`** (before that message existed:
  `IOException: Read-only file system : '/home/site/wwwroot/wwwroot/vclient'`). The package was
  published without the client build, and the app exits at startup, over and over. Roll back,
  then look at the pipeline run's "Build Vue.js ClientApp" step to see why `yarn build` produced
  nothing. This took production down on 2026-12-26 from 14:36 UTC: the package (build
  20261226.1, commit `d8f19392`) was 58 MB against the usual 63 MB, with no `wwwroot/vclient`
  and no precompressed `.br`/`.gz` assets. The same commit built locally produces both, so the
  cause was in that run, and its log is the only record of it. The pipeline now refuses such a
  package before deploying it.
- **App won't start / startup timeout.** Check Kudu logs for credential errors. Verify the
  managed identity is on and its grants exist (see
  [provision-app-service § Phase 6](provision-app-service.md#phase-6-troubleshooting)).
  `WEBSITES_INCLUDE_CLOUD_CERTS=true` can add 2–3 minutes to startup.
- **`KeyVaultReferenceException ... Forbidden`.** The app's identity lacks a Get/List
  **access policy** on Key Vault `music4dance`. RBAC roles on that vault do nothing. After
  fixing, restart the app; there's no need to redeploy.
- **Wrong mode or target app.** The parameters were overridden by variables, or not selected at
  run time.
- **Self-contained only:** the startup command must be `/home/site/wwwroot/m4d`, which the
  pipeline sets. Data protection keys live in `$HOME/site/keys`. If users are logged out after
  every restart, check that `HOME` is set and the directory is writable.

Useful console commands (Kudu / SSH):

```bash
printenv | grep -E 'PORT|HOME|SELF_CONTAINED|WEBSITE|SEARCHINDEX|M4D_DATA_ROOT'
ls -la $HOME/site/keys/
tail -f /home/LogFiles/Application/*.log
```
