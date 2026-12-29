# Refresh the page search index

**Type:** Runbook
**Status:** Current
**Last verified:** 2026-12-29
**Code:** `.github/workflows/page-index.yaml`, `SelfCrawler/Indexer.cs`, `m4dModels/PageIndexSync.cs`

Re-crawls the site's content pages and replaces the `pages` index on `m4d.search.windows.net`,
which backs the "general pages" section of `/search`. Why it works this way, and the checks it
runs before writing, are in [search/page-search](../search/page-search.md).

The **Page index** GitHub workflow does this every Monday. Run it by hand to refresh sooner.
Crawl locally only when the workflow can't run, or to test a change to the crawler.

## When to use

- After a deploy that changes the text of a content page (About, FAQ, a dance style page and so on)
- After dance descriptions or links are edited in production
- After adding a dance, or a site-map entry with `Crawl = true`

## Run the workflow (the usual way)

1. On GitHub, open Actions, Page index, and choose **Run workflow** on `main`.
2. When it finishes (about four minutes), the **Update the index** step's log ends with
   `Index updated: N pages uploaded, M deleted (was K)` and lists any deleted keys.
3. If it **fails**, open the failed step:
   - **Crawl** failed: the crawl broke one of the checks, and nothing was written. The
     `page-index` artifact holds the rejected crawl (`SearchIndex.rejected.json`); fix the
     cause and rerun. If Chrome didn't start, compare the **Show Chrome version** step with
     the error.
   - **Sign in to Azure** failed: check the `page-index` environment's variables and the
     identity's federated credential
     ([below](#recreating-the-workflows-azure-access)).
   - **Update the index** failed: read its message. Too few pages compared with the index
     means pages were removed; if that was on purpose, run the crawl locally with
     `M4D_CRAWL_ALLOW_SHRINK` (below), since the workflow doesn't set it.

## Run the crawl locally (fallback)

### Prerequisites / access

- Chrome installed (Selenium Manager fetches the matching driver)
- `az login` as an account with **Search Index Data Contributor** on the `m4d` Search service
  (the upload uses `DefaultAzureCredential`)
- Either the production origin (recommended), or a local dev server with a reasonably current
  database (use the `reload-local-data` skill if it's old)

### Steps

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
2. Run just the indexing test. It writes to the live index, so it needs the opt-in variable;
   without it, the test fails before crawling:

   ```powershell
   $env:M4D_CRAWL_WRITE_INDEX = "true"
   dotnet test SelfCrawler/SelfCrawler.csproj --filter "FullyQualifiedName~Indexer.CrawlAndStore" --logger "console;verbosity=detailed"
   ```

   (The `Server: Test SelfCrawler` task runs every SelfCrawler test and crawls the site three
   times.) A full crawl takes two to three minutes. Clear the variable afterwards
   (`Remove-Item Env:M4D_CRAWL_WRITE_INDEX`), so a later run in the same window can't write.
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
`Indexer.SinglePage` and run that test (with `M4D_CRAWL_WRITE_INDEX` set).

## Verification

- Spot-check the saved JSON for a page you expect to have changed.
- Search the live site (`https://www.music4dance.net/search?search=<a phrase from the change>`)
  and check the page appears under "general pages".

## Rollback

Every workflow run keeps its crawl as the `page-index` artifact for 90 days, so the usual way
back is to download `SearchIndex.json` from the last good run. A local crawl that passes the
checks overwrites the local JSON file, so copy it first if you want it. To restore a saved crawl, point `M4D_CRAWL_OUTPUT` at it, set `M4D_CRAWL_WRITE_INDEX` to `true` and run `Indexer.LoadAndStore`
(which doesn't start Chrome). That runs the same checks and makes the index match the file
exactly, deleting pages that aren't in it.

## Recreating the workflow's Azure access

The workflow's access was set up by hand on 2026-11-27 and costs nothing. To rebuild it (for
example after the identity was deleted), sign in as an owner of the subscription and run:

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

Then, in the repository's settings, create (or check) the `page-index` environment:
deployment branches limited to `main` ("Selected branches and tags"), and the variables
`AZURE_CLIENT_ID` (the identity's `clientId`, from `az identity show -g m4d-Web -n
m4d-page-indexer --query clientId -o tsv`) and `AZURE_TENANT_ID`. They're variables, not
secrets. The federated credential's subject names the environment, so only a job running in it
can get a token.

## Related

- [search/page-search](../search/page-search.md): how page search and the index work
- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md#page-index): the workflow among the other workflows
