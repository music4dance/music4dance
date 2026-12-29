# Page Search (site-wide free-text search)

**Type:** Reference
**Status:** Current
**Last verified:** 2026-11-28
**Code:** `m4d/APIControllers/SearchController.cs`, `m4dModels/PageSearch.cs`,
`m4dModels/PageIndexSync.cs`, `SelfCrawler/Indexer.cs`, `SelfCrawler/Crawler.cs`, `m4d/ClientApp/src/pages/search/`,
`m4d/Views/Home/SiteMap.cshtml`, `m4d/ViewModels/SiteMapInfo.cs`

The "general pages" section of the site search: free-text search over the site's own content
pages (dance pages, About, FAQ and so on), as opposed to the song library. Its index is built
offline by a Selenium crawler in `SelfCrawler`, which the weekly Page index GitHub workflow runs
against production ([automatic refresh](#automatic-refresh)). It can also be run by hand
([runbooks/refresh-page-index](../runbooks/refresh-page-index.md)).

## Where it shows up

`/search?search=...` renders `pages/search/App.vue`, which runs four independent searches and
shows each in its own section:

| Section | Component | Source |
| --- | --- | --- |
| Songs | `SongResults.vue` | The song index ([song-search-service](song-search-service.md)) |
| General pages | `PageResults.vue` | **This doc**: `GET /api/search` over the `pages` index |
| Blog posts | `PostResults.vue` | WordPress.com public API, `music4dance.blog` posts |
| Help | `HelpResults.vue` | WordPress.com public API, `music4dance.blog` pages |

Blog and help content isn't in the `pages` index. It lives on WordPress and is searched there.

## The index

| | |
| --- | --- |
| Service | `m4d.search.windows.net`, a **Free tier** Azure AI Search service, separate from the paid `music4dance.search.windows.net` that holds the song indexes |
| Index | `pages` |
| Config | `PageIndex` section in `m4d/appsettings.json` (`endpoint`, `indexname`) |
| Auth | RBAC through `DefaultAzureCredential`, the same as the song indexes: the app's managed identity reads, and the person running the crawler needs **Search Index Data Contributor** on the service to upload |
| Schema | `PageSearch`: `Url` (key, `SimpleField`), `Title`, `Description`, `Content` (all `SearchableField`) |

No code in the repo creates the index or updates its schema; the attributes on `PageSearch`
match the index as it exists. A schema change means editing the index on the service.

**Keys.** Azure Search keys can't contain `/`, `(`, `)` or `?`, so `PageSearch.GetEncoded`
maps them to `_`, `=OP=`, `=CP=` and `=QST=` before upload (`dances/waltz` becomes
`dances_waltz`, `customsearch?name=holiday` becomes `customsearch=QST=name=holiday`), and
`GetDecoded` reverses that and adds a leading `/` when results come back. A page URL that
contains `_` would not round-trip; none do today.

**Why a separate service.** It started out that way and has stayed so for two reasons. It's
free, and it isolates page search from song-search throttling: each Search service has its own
circuit breaker and health name (`PageSearchService` for this one), see
[service-resilience](../infrastructure/service-resilience.md). Search RBAC can only be granted
per service, not per index ([contributor-test-environments](../dev-testing/contributor-test-environments.md)),
so a separate service also means a credential that can write the `pages` index can't touch the
song indexes.

## Query path

1. `PageResults.vue` calls `GET /api/search?search=<text>` on mount.
2. `SearchController.Get` returns `400` for an empty query and `503` (with a "try again" message)
   when `PageSearchService` is unhealthy or the query is throttled (`503`/`429`).
3. Otherwise it runs a `Simple` query with `Size = int.MaxValue`, selects `Url`, `Title` and
   `Description` (not `Content`), decodes the keys, and returns the list as camelCase JSON.
4. The client prefixes each `url` with `window.location.origin` and strips a leading
   `music4dance catalog:` (and the space after it) from titles.

## How the index is built

The index is a snapshot of the rendered site, taken by `SelfCrawler/Indexer.cs` (an MSTest
class, so it's run with `dotnet test`).

1. **Page list.** `Crawler.CrawlPages` opens `/home/sitemap` and collects every
   `a.m4d-content` link. Those are the site-map entries marked `Crawl = true` in
   `SiteMapInfo.LoadCategories` (the dance style pages, Country, Wedding, the Holiday, Halloween
   and Broadway custom searches, Home, About, FAQ, Credits, Reading List and the other info
   pages) plus one "Info" link per dance from `SiteMap.cshtml`. Adding `Crawl = true` to a
   site-map entry is how a page gets into search. `Check = true` only has the error checker load
   it.
2. **Rendering.** The pages are Vue apps rendered in the browser, so the crawler drives a real
   Chrome through Selenium (in a window by default, headless with `M4D_CRAWL_HEADLESS=true`;
   `--ignore-certificate-errors`, 2-minute timeouts) rather than fetching HTML. Chrome starts
   only for the tests that crawl, so `LoadAndStore` runs without it.
3. **Extraction** (`Indexer.CrawlPage`): `Title` is the document title less its
   `- Music4Dance: Shall we dance...to music?` suffix; `Description` is
   `meta[name=description]`; `Content` is the visible text of `#body-content` (falling back to
   `<body>` and logging the page). `/` is stored as `home`.
4. **Check.** `PageIndexSync.Problems` (in `m4dModels`, unit-tested in `PageIndexSyncTests`)
   rejects the crawl, and nothing is written to the index, if it found no pages, or fewer than
   90% of the pages the index holds; if a page has no URL or two URLs encode to the same key;
   or if any page has empty content, a title that marks an error, sign-in or Cloudflare
   challenge page (`Error`, `Log in`, `Just a moment`, `Attention Required`), or no
   `#body-content`. A broken crawl therefore leaves the previous index alone. The test fails
   with the list of problems.
5. **Save.** A crawl that passes is written as JSON to `C:\Temp\SearchIndex.json` (by
   default), replacing the last good crawl. One that fails goes to `SearchIndex.rejected.json`
   beside it instead, so the last good file is still there to roll back to. Pages with no
   `#body-content` are also listed in a `.nobody.txt` file beside the JSON, so `LoadAndStore`
   can check them too; it's only written when there are some.
6. **Replace.** Every crawled page is uploaded (`UploadDocuments`, replacing by key), then the
   keys in the index that the crawl didn't produce (`PageIndexSync.StaleKeys`) are deleted, so
   pages that have left the site map leave search too. Any failed document fails the test.

| Test method | What it does |
| --- | --- |
| `CrawlAndStore` | Crawl, check, save, replace the index. The normal refresh. |
| `Crawl` | Crawl, check (all but the 90% check, which needs the index) and save the JSON; touches no index, so it needs no Azure access |
| `LoadAndStore` | Check and replace the index from a previously saved JSON file |
| `SinglePage` | Crawl and upload one hard-coded URL (`/home/readinglist`); deletes nothing |

The indexer is configured by environment variables. Unset, they give the manual defaults. The
link and error checkers in `SelfCrawler` crawl localhost or their test URL; only the error
checker's test-site runs read one of them, `M4D_CRAWL_HEADLESS`.

| Variable | Default | Meaning |
| --- | --- | --- |
| `M4D_CRAWL_ROOT` | `https://localhost:5001` | The site to crawl. Use `https://msc4dnc.azurewebsites.net` for production: `www` is behind Cloudflare Bot Fight Mode |
| `M4D_CRAWL_HEADLESS` | `false` | `true` runs Chrome without a window |
| `M4D_CRAWL_OUTPUT` | `C:\Temp\SearchIndex.json` | Where the JSON is saved and `LoadAndStore` reads it from |
| `M4D_CRAWL_ALLOW_SHRINK` | `false` | `true` skips the 90% check, after removing pages on purpose |
| `M4D_CRAWL_WRITE_INDEX` | `false` | `true` lets `CrawlAndStore`, `LoadAndStore` and `SinglePage` write to the index. Without it they fail before crawling, so running the whole project can't change site search |

The crawler appends `m4d-indexer` to Chrome's user agent (and turns `HeadlessChrome` into
`Chrome`), so its requests are easy to find in the request log and the BotFilter lists don't
serve it the bot stub. The site map can link a page twice; the crawler crawls it once.

With the default root a refresh indexes **whatever the local dev server renders**. That's the
local database, so dance descriptions are as fresh as the last
[reload from production](../../.claude/skills/reload-local-data/SKILL.md), and static page text is
whatever branch is checked out. Pointing `M4D_CRAWL_ROOT` at the production origin indexes the
live site instead.

**What makes the index go stale.** Static page text changes with a deploy; dance descriptions
and links are edited in the database (`PATCH api/dances/{id}`, see
[dance-domain-model](../dances/dance-domain-model.md)) and change without a deploy; adding a
dance or a site-map entry adds a page. None of these update the index until the crawler runs
again: normally the next Monday's workflow run (GitHub stops a schedule after 60 days without
repository activity).

## Automatic refresh

The **Page index** workflow (`.github/workflows/page-index.yaml`) refreshes the index every
Monday at 11:00 UTC. Run it by hand (Actions, Page index, Run workflow) after a deploy that
changes page text. On `windows-latest` it:

1. Builds `SelfCrawler`.
2. Runs `Indexer.Crawl` headless against `https://msc4dnc.azurewebsites.net`. This needs no
   Azure access. A crawl that fails the checks is saved as `.rejected.json` and stops the run.
3. Signs in to Azure (`azure/login`).
4. Runs `Indexer.LoadAndStore`, which checks the saved crawl against the index (including the
   90% check) and replaces the index.
5. Uploads the output folder (the indexed crawl, or the rejected one) as the `page-index`
   artifact, kept 90 days. A saved `SearchIndex.json` can be restored with `LoadAndStore`.

The crawl comes before the sign-in because the federated sign-in rests on GitHub's OIDC token,
which lasts only minutes, too short to cover a build and a crawl. Both test steps name their
test exactly and pass `RunConfiguration.TreatNoTestsAsError=true`, so a renamed test fails the
run rather than passing with nothing run. A run takes about four minutes, half of it the build.
GitHub emails whoever last changed the schedule when a scheduled run fails.

**Access.** The job runs in the `page-index` GitHub environment, which deploys from `main` only
and holds `AZURE_CLIENT_ID` and `AZURE_TENANT_ID` as variables; no secret is stored. Those name
the user-assigned managed identity `m4d-page-indexer` (resource group `m4d-Web`), whose
federated credential accepts only `repo:music4dance/music4dance:environment:page-index`. Its one
role is **Search Index Data Contributor** on the `m4d` service. Because `pages` has that service
to itself, the job can write `pages` and nothing else: no song index, no database, no App
Service. It signs in with `allow-no-subscriptions`, since it has no subscription role, and the
indexer's `DefaultAzureCredential` (with managed identity excluded, since the runners are Azure
VMs) takes its token from that Azure CLI sign-in. To rebuild this access, see
[runbooks/refresh-page-index](../runbooks/refresh-page-index.md#recreating-the-workflows-azure-access).
CI is described in [ci-cd-and-release](../infrastructure/ci-cd-and-release.md#page-index).

**Bot defenses.**

- **It crawls the origin, not `www`.** Cloudflare Bot Fight Mode is on, and on the Free plan it
  can't be skipped for a path, host or header ([plans/cloudflare-migration](../plans/cloudflare-migration.md)).
  A headless browser from a GitHub datacenter IP is the traffic it challenges. Only the bare
  apex redirects to `www`, so the default host serves the pages directly.
- **Cloudflare Phase 7 (origin lock), if it's ever done, must keep a way in for the job.**
  Runner IPs aren't fixed, so that means a secret header the lock exempts, or a self-hosted
  runner. The Phase 7 section of the Cloudflare plan lists this.
- **CrawlerThrottle** limits only crawler user agents (20 a minute on `/dances`,
  `/customsearch` and `/song`). The job's user agent isn't one, and it loads about 80 pages a
  week, one at a time.

**Why it works this way.** The constraint was no new paid service. GitHub Actions minutes are
free for a public repository, and the identity and its federated credential cost nothing. The
alternatives considered:

| Option | Why not |
| --- | --- |
| A step after the production deploy in Azure DevOps | It misses database edits to dance descriptions, which never go through a deploy, and ties a crawl failure to a deploy. Still worth adding as an extra trigger (see below). |
| Build the documents inside the app, without a browser | Dance descriptions are in memory, but static page text exists only in the compiled Vue bundles, so it would need a second extractor kept in step with the first. Revisit if server-side rendering ships (option E in [plans/bot-load-and-public-page-rendering](../plans/bot-load-and-public-page-rendering.md)). |
| An Azure AI Search indexer | Indexers pull from data sources (Blob, SQL, Cosmos DB); there's no website source, so the crawl would still have to write somewhere first. |
| Client-side search over a prebuilt JSON | Drops a service but needs the same crawl, and adds a download to the search page. |
| Move `pages` to the paid `music4dance` service | Would give the job's credential write access to the song indexes (RBAC is per service) and put page search behind song-search throttling. Kept as the fallback if the Free tier service is lost. |
| A scheduled run on a home machine | Depends on that machine being on, and on its local database being fresh. |

## Known issues

- **The query isn't URL-encoded** in `PageResults.vue` (nor in `PostResults.vue` and
  `HelpResults.vue`): a search containing `&` or `#` is cut short.
- **`Server: Test SelfCrawler` runs the whole project**, which crawls three times
  (`CrawlAndStore`, `Crawl`, `SinglePage`) and runs the link and page checkers as well. Filter to
  `Indexer.CrawlAndStore` to refresh just the index (the runbook does).

## Future improvements

- URL-encode the query in the three search-result components.
- Start the Page index workflow after each production deploy (from the Release workflow),
  so static text changes reach search the same day.
- Open an issue when a run fails, rather than rely on the failure email alone.

## History

- 2023-03-31: `SelfCrawler` added as a link checker and pre-release test (Azure DevOps PR 378).
- 2025-03-25: Page search rebuilt on the current Azure Search SDK, with the `Indexer` crawl and
  upload (Azure DevOps PR 548).
- 2026-11-19: Page search given its own health name and circuit breaker, `PageSearchService`.
- 2026-11-26: This doc written. The indexer made safe to run unattended: settings from
  environment variables, headless mode, a tagged user agent, checks before writing, stale
  pages deleted, failures fail the test (#447).
- 2026-11-27: The `m4d-page-indexer` identity and the `page-index` GitHub environment set up.
- 2026-11-28: A by-hand `CrawlAndStore` against production added the missing Pattern and Triple
  Two pages and deleted the two stale documents. The weekly Page index workflow (#448) then ran
  for the first time (77 pages, nothing to delete), and the page-index-automation plan was
  folded into this doc.
- 2026-12-29: Index writes need `M4D_CRAWL_WRITE_INDEX=true` (#533).

## Related

- [runbooks/refresh-page-index](../runbooks/refresh-page-index.md): running the workflow, or the crawl locally
- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md#page-index): the Page index workflow among the other workflows
- [blog-help-sitemap](../pages/blog-help-sitemap.md): the site map the crawler reads its page list from
- [service-resilience](../infrastructure/service-resilience.md): the per-service circuit breakers
- [song-search-service](song-search-service.md): the song half of `/search`
