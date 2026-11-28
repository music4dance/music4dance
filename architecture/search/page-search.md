# Page Search (site-wide free-text search)

**Type:** Reference
**Status:** Current
**Last verified:** 2026-11-28
**Code:** `m4d/APIControllers/SearchController.cs`, `m4dModels/PageSearch.cs`,
`m4dModels/PageIndexSync.cs`, `SelfCrawler/Indexer.cs`, `SelfCrawler/Crawler.cs`, `m4d/ClientApp/src/pages/search/`,
`m4d/Views/Home/SiteMap.cshtml`, `m4d/ViewModels/SiteMapInfo.cs`

The "general pages" section of the site search: free-text search over the site's own content
pages (dance pages, About, FAQ and so on), as opposed to the song library. Its index is built
offline by a Selenium crawler in `SelfCrawler`. The weekly Page index GitHub workflow runs that
crawler against production ([ci-cd-and-release](../infrastructure/ci-cd-and-release.md#page-index)),
and it can also be run by hand ([runbooks/refresh-page-index](../runbooks/refresh-page-index.md)).
The rollout is tracked in [plans/page-index-automation](../plans/page-index-automation.md).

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
   site-map entry is how a page gets into search.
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
link and error checkers in `SelfCrawler` ignore them and crawl localhost or their test URL.

| Variable | Default | Meaning |
| --- | --- | --- |
| `M4D_CRAWL_ROOT` | `https://localhost:5001` | The site to crawl. Use `https://msc4dnc.azurewebsites.net` for production: `www` is behind Cloudflare Bot Fight Mode |
| `M4D_CRAWL_HEADLESS` | `false` | `true` runs Chrome without a window |
| `M4D_CRAWL_OUTPUT` | `C:\Temp\SearchIndex.json` | Where the JSON is saved and `LoadAndStore` reads it from |
| `M4D_CRAWL_ALLOW_SHRINK` | `false` | `true` skips the 90% check, after removing pages on purpose |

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

## Known issues

- **The index is out of date until the workflow first runs.** A crawl on 2026-11-26 found two
  dance pages (Pattern, Triple Two) missing from search, and two stale documents
  (`song_holidaymusic`, and `dances_tango-=OPballroom=CP` from an old key encoding) that the
  first `CrawlAndStore` deletes.
- **The query isn't URL-encoded** in `PageResults.vue` (nor in `PostResults.vue` and
  `HelpResults.vue`): a search containing `&` or `#` is cut short.
- **`Server: Test SelfCrawler` runs the whole project**, which crawls three times
  (`CrawlAndStore`, `Crawl`, `SinglePage`) and runs the link and page checkers as well. Filter to
  `Indexer.CrawlAndStore` to refresh just the index (the runbook does).

## Future improvements

- Fold [plans/page-index-automation](../plans/page-index-automation.md) into this doc once the
  workflow has run.
- URL-encode the query in the three search-result components.

## History

- 2023-03-31: `SelfCrawler` added as a link checker and pre-release test (Azure DevOps PR 378).
- 2025-03-25: Page search rebuilt on the current Azure Search SDK, with the `Indexer` crawl and
  upload (Azure DevOps PR 548).
- 2026-11-19: Page search given its own health name and circuit breaker, `PageSearchService`.
- 2026-11-26: This doc written. The indexer made safe to run unattended: settings from
  environment variables, headless mode, a tagged user agent, checks before writing, stale
  pages deleted, failures fail the test (PR 1 of
  [plans/page-index-automation](../plans/page-index-automation.md)).
- 2026-11-28: The weekly Page index workflow (PR 2 of the plan).

## Related

- [runbooks/refresh-page-index](../runbooks/refresh-page-index.md): refreshing the index by hand
- [plans/page-index-automation](../plans/page-index-automation.md): refreshing it automatically
- [blog-help-sitemap](../pages/blog-help-sitemap.md): the site map the crawler reads its page list from
- [service-resilience](../infrastructure/service-resilience.md): the per-service circuit breakers
- [song-search-service](song-search-service.md): the song half of `/search`
