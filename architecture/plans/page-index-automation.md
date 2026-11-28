# Page index automation

**Type:** Plan
**Status:** Partially implemented (the indexer changes, 2026-11-26; the Azure setup,
2026-11-27; the workflow, 2026-11-28; waiting on the first run)
**Last verified:** 2026-11-28
**Code:** `SelfCrawler/Indexer.cs`, `SelfCrawler/Crawler.cs`, `.github/workflows/page-index.yaml`

Refresh the `pages` index behind site search on a schedule, instead of a person running the
`SelfCrawler` indexer by hand ([runbooks/refresh-page-index](../runbooks/refresh-page-index.md)).
How page search works today is in [search/page-search](../search/page-search.md).

**Constraint:** no new paid services. The Free tier `m4d` Search service and spare capacity on
the paid `music4dance` service are both available.

## Recommendation

Run the existing crawler as a **weekly GitHub Actions job** against production, signing in to
Azure with a keyless federated credential that can write only the `pages` index. Make the indexer
safe to run unattended first: it should fail loudly, delete pages that have gone, and refuse to
upload a broken crawl.

Why this one:

- **It costs nothing.** The repo is public, so Actions minutes are free. A user-assigned managed
  identity and its federated credential are free, and the index stays on the Free tier service.
- **It reuses what works.** Pages are Vue apps rendered in the browser, so getting their text
  needs a browser. The crawler already does that; this only changes where it runs and what it
  crawls.
- **It picks up every kind of change.** A schedule catches database edits to dance descriptions,
  which never go through a deploy, as well as deploys. Kick it off by hand (`workflow_dispatch`)
  right after a deploy that changes page text.
- **It keeps GitHub's access small.** Search RBAC is per service, not per index. Because the
  `pages` index has a service to itself, the job's identity can write `pages` and nothing else:
  no song index, no SQL, no App Service.

## Design

### 1. Make the indexer safe to run unattended (code): built

Built as planned, apart from these changes. The checks live in `m4dModels/PageIndexSync.cs`
so CI can unit-test them. The duplicate check rejects only two *different* URLs that encode
to the same key, and the crawler skips a URL the site map links twice. The user agent is set
after Chrome starts, through the CDP `Emulation.setUserAgentOverride` command (Chrome's own
string with `HeadlessChrome` turned into `Chrome` and `m4d-indexer` appended), not with a
`--user-agent` argument, so the workflow needs no user-agent setting of its own. A crawl that
fails the checks is saved beside the output file, as `.rejected.json`, rather than over the
last good one. The as-built behavior is
in [search/page-search](../search/page-search.md#how-the-index-is-built). A headless crawl of
`msc4dnc.azurewebsites.net` on 2026-11-26 found 77 pages, all passing the checks, and the custom
searches were served their real song lists, not the bot stub.

The original design:

| Change | Detail |
| --- | --- |
| Root from config | `M4D_CRAWL_ROOT`, default `https://localhost:5001`. The job uses `https://msc4dnc.azurewebsites.net` (see [Cloudflare](#cloudflare-and-bot-defenses)). |
| Headless | `M4D_CRAWL_HEADLESS=true` adds `--headless=new` and a fixed window size. |
| Identifiable user agent | Set `--user-agent` to Chrome's own string with `m4d-indexer` appended after a space. Headless Chrome otherwise sends `HeadlessChrome`, which the BotFilter lists (in App Configuration) may class as a crawler, and then `/customsearch` would be served the bot stub. The suffix makes the job easy to pick out in the request log. Check that `m4d-indexer` matches no BotFilter or CrawlerThrottle fragment. |
| Output path | `M4D_CRAWL_OUTPUT`, default `C:\Temp\SearchIndex.json`. The job writes to `$RUNNER_TEMP` and uploads the file as a workflow artifact, which gives a record of what was indexed and a file to roll back to. |
| Fail loudly | Remove the catch-all in `UploadPages`, and throw if any `IndexingResult` has `Succeeded == false`. |
| Delete removed pages | After uploading, list every key in the index (`Search("*")`, select `Url`) and `DeleteDocuments` the ones the crawl didn't produce. |
| Sanity checks before any write | Abort, writing nothing, if: the crawl found fewer than 90% as many pages as the index holds; any page has empty `Content`; any title looks like an error or challenge page (`Error`, `Just a moment`, `Sign in`); or any page fell back to `<body>`. A bad crawl then leaves yesterday's index in place, so adding deletion can't empty the index. |

### 2. The workflow (`.github/workflows/page-index.yaml`): built

Built from the sketch below, with these changes. It runs on `windows-latest`, like CI-SERVER,
which already builds the solution there, rather than on Linux. In place of one
`CrawlAndStore` step, it runs `Indexer.Crawl` first and `Indexer.LoadAndStore` after signing
in to Azure, because the federated sign-in lasts only minutes, too short to cover a build and a
crawl. A test filter that matches nothing fails the step. A step prints the runner's Chrome
version, to help when the browser fails to start. The run has a 30-minute timeout and never
overlaps another run. The output goes to a folder, and the whole
folder is uploaded, so a rejected crawl (`.rejected.json`, `.nobody.txt`) is kept as well as
an accepted one. As-built details are in
[ci-cd-and-release](../infrastructure/ci-cd-and-release.md#page-index).

The original sketch:

```yaml
name: Page index
on:
  schedule:
    - cron: "0 11 * * 1" # Mondays, after the nightly E2E slot
  workflow_dispatch:
permissions:
  contents: read
  id-token: write # federated sign-in to Azure
jobs:
  index:
    runs-on: ubuntu-latest # Chrome is preinstalled; Selenium Manager fetches the driver
    environment: page-index # holds the Azure ids; deployable from main only
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: "10.x"
      - uses: azure/login@v2
        with:
          client-id: ${{ vars.AZURE_CLIENT_ID }}
          tenant-id: ${{ vars.AZURE_TENANT_ID }}
          # The identity has no role on the subscription, only on the m4d Search service
          allow-no-subscriptions: true
      - name: Crawl and index
        run: dotnet test SelfCrawler/SelfCrawler.csproj --filter "FullyQualifiedName~Indexer.CrawlAndStore" --logger "console;verbosity=normal"
        env:
          M4D_CRAWL_ROOT: https://msc4dnc.azurewebsites.net
          M4D_CRAWL_HEADLESS: "true"
          M4D_CRAWL_OUTPUT: ${{ runner.temp }}/SearchIndex.json
      - uses: actions/upload-artifact@v4
        if: (!cancelled())
        with:
          name: page-index
          path: ${{ runner.temp }}/SearchIndex.json
          retention-days: 90
```

`DefaultAzureCredential` picks up the Azure CLI sign-in that `azure/login` leaves behind, so the
indexer's `CreateSearchClient` needs no change. When a scheduled run fails, GitHub emails the
person who last changed the workflow's schedule. CI-SERVER keeps its `FullyQualifiedName!~SelfCrawler` filter;
this is the only workflow that runs a SelfCrawler test, and it runs only that one.

If `SelfCrawler` turns out not to build or run on Linux, use `windows-latest`, which also has
Chrome.

`SelfCrawler` used to reference the `Selenium.WebDriver.ChromeDriver` package, which ships a
fixed ChromeDriver version, and a driver only works with the matching Chrome. The runner's
Chrome updates every few weeks, so the job would have broken whenever the two drifted apart.
PR 2 dropped the package: Selenium Manager (part of `Selenium.WebDriver`) now fetches the
driver that matches whatever Chrome is installed, on the runner and locally.

### 3. Azure setup (one-off, no cost): done

Done on 2026-11-27 as described here: the identity, its federated credential and role, and the
`page-index` environment limited to `main`, with its two variables.

The client and tenant ids aren't secrets, so they go in the environment's
variables and no secret is stored anywhere.

```powershell
$rg = "m4d-Web" # the resource group of the m4d Search service
az identity create -g $rg -n m4d-page-indexer
az identity federated-credential create -g $rg --identity-name m4d-page-indexer `
  --name github-page-index --issuer https://token.actions.githubusercontent.com `
  --subject "repo:music4dance/music4dance:environment:page-index" `
  --audiences api://AzureADTokenExchange
$principal = az identity show -g $rg -n m4d-page-indexer --query principalId -o tsv
$search = az search service show -g $rg -n m4d --query id -o tsv
az role assignment create --assignee-object-id $principal --assignee-principal-type ServicePrincipal `
  --role "Search Index Data Contributor" --scope $search
```

In GitHub, create the `page-index` environment, limit its deployment branches to `main`, and set
`AZURE_CLIENT_ID` (the identity's `clientId`) and `AZURE_TENANT_ID`. `azure/login` signs in
with `allow-no-subscriptions`, since the identity can't see the subscription; the indexer's
`DefaultAzureCredential` then gets its Search token from that Azure CLI sign-in.
The federated subject names that environment, so only a job running in it on `main` can get a
token.

### Cloudflare and bot defenses

- **Crawl `msc4dnc.azurewebsites.net`, not `www`.** Bot Fight Mode is on, and on the Free plan it
  can't be skipped for a path, host or header
  ([plans/cloudflare-migration](cloudflare-migration.md)). A headless browser from a GitHub
  datacenter IP is the traffic it challenges. The Logic Apps and the deploy pipeline already use
  the `azurewebsites.net` host for this reason, and only the bare apex redirects to `www`, so
  the default host serves the pages directly.
- **Cloudflare Phase 7 (origin lock), if it's ever done, must leave a way in for this job.**
  Runner IPs aren't fixed, so that means a shared-secret header the lock exempts, or moving
  the crawl to a self-hosted runner. Add that to Phase 7's list of things to keep working.
- **CrawlerThrottle** limits only crawler user agents (20 a minute on `/dances`, `/customsearch`
  and `/song`). The job's user agent isn't one, and it loads about 80 pages a week, one at a
  time.

## Rollout

1. PR 1: the indexer changes in section 1. **Built.** Then run `CrawlAndStore` by hand against
   `msc4dnc.azurewebsites.net` once, to delete the two stale documents and add the two missing
   dance pages.
2. Azure setup and the GitHub environment (section 3). **Done.**
3. PR 2: the workflow. **Built.** Once it's merged, trigger it by hand (Actions, Page index,
   Run workflow), check the artifact and a live search, then leave the schedule on. That first
   run replaces the by-hand `CrawlAndStore` in step 1.
4. Fold this plan into [search/page-search](../search/page-search.md), turn
   [runbooks/refresh-page-index](../runbooks/refresh-page-index.md) into "run the workflow" (with
   the local crawl as the fallback), update the GitHub-has-no-Azure-access row in
   [ci-cd-and-release](../infrastructure/ci-cd-and-release.md), and change `CLAUDE.md`'s
   "SelfCrawler, never run in CI" to say that the one indexing job is the exception.

## Alternatives considered

| Option | Why not (for now) |
| --- | --- |
| **A step after the production deploy in Azure DevOps** | It already has Azure credentials, and deploys are when static text changes. But it misses database edits to dance descriptions, and ties a crawl failure to a deploy. It's still worth adding later as a trigger: the step could start the GitHub workflow, or run the same test. |
| **Build the index inside the app** (a hosted service writes documents from `DanceStats` and the site map, no browser) | Dance pages could be built that way, since their descriptions are in memory, but the static pages' text lives only in the compiled Vue bundles. That would need a second build-time extractor, giving two ways of producing content to keep in step. Worth revisiting if server-side rendering (option E in [plans/bot-load-and-public-page-rendering](bot-load-and-public-page-rendering.md)) ships: then the server can render page text itself and the crawler can go. |
| **An Azure AI Search indexer** | Indexers pull from data sources (Blob, SQL, Cosmos DB and so on). There's no website data source, so the crawl would still have to write somewhere first. |
| **Client-side search over a prebuilt JSON** (MiniSearch or similar) | It drops a service, but still needs the same crawl to produce the JSON, and adds a download to the search page. Not worth it while the Free tier works. |
| **Move `pages` to the paid `music4dance` service** | Not needed to automate. It would also give the job's credential write access to the song indexes (RBAC is per service) and put page search back behind song-search throttling. Keep it as a fallback if the Free tier service is ever lost. |
| **Scheduled run on a home machine** (Task Scheduler) | Free and needs no Azure setup, but it depends on that machine being on, and on the local database being fresh. |

## Open questions

- Is weekly right? Dance description edits are rare; weekly plus a manual run after deploys
  seems enough.
- Should the job also open an issue when the sanity checks abort, rather than rely on the
  failure email alone?
