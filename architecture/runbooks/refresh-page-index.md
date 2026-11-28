# Refresh the page search index

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-11-26
**Code:** `SelfCrawler/Indexer.cs`, `m4dModels/PageIndexSync.cs`

Re-crawls the site's content pages and replaces the `pages` index on `m4d.search.windows.net`,
which backs the "general pages" section of `/search`. Why it works this way, and the checks it
runs before writing, are in [search/page-search](../search/page-search.md).

The **Page index** GitHub workflow (`.github/workflows/page-index.yaml`) does this every
Monday. To refresh sooner, run it by hand: Actions, Page index, Run workflow. The steps below
are for running the crawl locally, when the workflow can't run or to test a change to the
crawler.

## When to use

- After a deploy that changes the text of a content page (About, FAQ, a dance style page and so on)
- After dance descriptions or links are edited in production
- After adding a dance, or a site-map entry with `Crawl = true`

## Prerequisites / access

- Chrome installed (Selenium Manager fetches the matching driver)
- `az login` as an account with **Search Index Data Contributor** on the `m4d` Search service
  (the upload uses `DefaultAzureCredential`)
- Either the production origin (recommended), or a local dev server with a reasonably current
  database (use the `reload-local-data` skill if it's old)

## Steps

1. Choose what to crawl.
   - **Production** (indexes the live site): set the root to the origin. Don't use `www`:
     Cloudflare's Bot Fight Mode may challenge an automated browser.

     ```powershell
     $env:M4D_CRAWL_ROOT = "https://msc4dnc.azurewebsites.net"
     ```

   - **Local**: leave `M4D_CRAWL_ROOT` unset, start the dev server on `https://localhost:5001`,
     and wait until the home page loads.

   Optionally set `$env:M4D_CRAWL_HEADLESS = "true"` to run without a Chrome window, and
   `$env:M4D_CRAWL_OUTPUT` to save the JSON somewhere other than `C:\Temp\SearchIndex.json`.
2. Run just the indexing test:

   ```powershell
   dotnet test SelfCrawler/SelfCrawler.csproj --filter "FullyQualifiedName~Indexer.CrawlAndStore" --logger "console;verbosity=detailed"
   ```

   (The `Server: Test SelfCrawler` task runs every SelfCrawler test and crawls the site three
   times.) A full crawl takes two to three minutes.
3. If the test **fails**, read its message. Problems with the crawl itself (too few pages, an
   empty page, an error or challenge page, a page with no `#body-content`) mean nothing was
   written to the index, and the crawl was saved as `SearchIndex.rejected.json` beside the
   output file (the last good JSON is untouched): look at it, fix the cause and rerun. If you removed pages on purpose and the crawl now finds
   fewer than 90% of the indexed pages, rerun with `$env:M4D_CRAWL_ALLOW_SHRINK = "true"`.
   A failed upload or delete names the documents that failed.
4. If it **passes**, the detailed output ends with
   `Index updated: N pages uploaded, M deleted (was K)` and lists any deleted keys.

To check a crawl without touching the index, run `Indexer.Crawl` instead: it runs the checks
that don't need the index and saves the JSON (or the rejected JSON), and needs no Azure access. To upload one page only, change the URL in
`Indexer.SinglePage` and run that test.

## Verification

- Spot-check the saved JSON for a page you expect to have changed.
- Search the live site (`https://www.music4dance.net/search?search=<a phrase from the change>`)
  and check the page appears under "general pages".

## Rollback

Each crawl that passes the checks overwrites the JSON file, so copy it first if you want a way
back. To restore a saved crawl, point `M4D_CRAWL_OUTPUT` at it and run `Indexer.LoadAndStore`
(which doesn't start Chrome). That runs the same checks and makes the index match the file
exactly, deleting pages that aren't in it.

## Related

- [search/page-search](../search/page-search.md): how page search and the index work
- [plans/page-index-automation](../plans/page-index-automation.md): replacing this runbook with a
  scheduled job
