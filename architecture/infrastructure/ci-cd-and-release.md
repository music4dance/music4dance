# CI/CD and Release

**Type:** Reference
**Status:** Current
**Last verified:** 2026-12-28
**Code:** `.github/workflows/ci-server.yaml`, `.github/workflows/ci-client.yaml`,
`.github/workflows/dco.yml`, `.github/workflows/e2e.yaml`, `.github/workflows/page-index.yaml`,
`.github/workflows/error-check.yaml`, `.github/workflows/build-package.yaml`,
`.github/workflows/deploy.yaml`, `.github/workflows/release.yaml`, `azure-pipelines.yml`,
`scripts/verify-line-endings.ps1`

How a change gets from a pull request to the test site and then to production: which checks run
on GitHub, what the `main` branch rules enforce, and how the Release and Deploy workflows (and
the Azure DevOps pipeline they replace) deploy.
Deployment *mechanics* (deployment modes, app settings, identity, health checks) live in
[hosting-and-identity](hosting-and-identity.md), and the procedure for running a deploy lives
in [runbooks/deploy](../runbooks/deploy.md). This doc doesn't repeat them.

## The two systems

| | GitHub Actions | Azure DevOps |
| --- | --- | --- |
| Definition | `.github/workflows/*` | `azure-pipelines.yml` (the only pipeline file) |
| Job | Build, lint, test, sign-off check, nightly e2e, weekly page index, error check of a deployed site, deploy to `m4d-test` or `msc4dnc`, release | Build and deploy to `m4d-test` or `msc4dnc` (the fallback) |
| Runs | Automatically on PRs and pushes to `main`; e2e nightly; page index weekly; deploys and releases by hand | Manually, with runtime parameters |
| Touches Azure | The Page index and Deploy workflows, each through a keyless federated credential with one narrow role (writing the `pages` search index; Website Contributor on one app). No secrets, no service connections | Yes, through the `m4d-release` service connection |

The two are not linked. Releases and deploys now run from GitHub (see
[Release](#release)); `azure-pipelines.yml` stays as the fallback, and the only way to deploy
self-contained or with Run From Package off, until it's retired (see
[Future improvements](#future-improvements)). The Azure pipeline doesn't look at GitHub check
results or run any tests itself.

## GitHub workflows

| Workflow (`name:`) | File | Triggers | Runner | What it checks |
| --- | --- | --- | --- | --- |
| CI-SERVER | `ci-server.yaml` | PR to `main`, push to `main`, manual, callable | `windows-latest` | `dotnet restore`; `dotnet build --configuration Release --no-restore -warnaserror`; `dotnet test` with `--filter FullyQualifiedName!~SelfCrawler` |
| CI-CLIENT | `ci-client.yaml` | PR to `main`, push to `main`, manual, callable | `ubuntu-latest` | Line endings; `yarn lint:ci`; `yarn build` (which includes type-check); `yarn run test:ci` |
| DCO | `dco.yml` | PR to `main` | `ubuntu-latest` | Every commit in the PR has a `Signed-off-by:` trailer |
| E2E | `e2e.yaml` | Nightly at 10:00 UTC, manual, callable | `ubuntu-latest` | Playwright suite against `m4d.Sandbox` |
| Page index | `page-index.yaml` | Mondays at 11:00 UTC, manual | `windows-latest` | Not a check: crawls the production origin and refreshes the `pages` search index |
| Error check | `error-check.yaml` | Manual, callable | `windows-latest` | The pages on a deployed site's site map load without browser console errors |
| Build package | `build-package.yaml` | Callable | `ubuntu-latest` | Not a check: builds a commit's deployable zip |
| Deploy | `deploy.yaml` | Manual, from `main`; callable | `ubuntu-latest` | Not a check: deploys a package to `m4d-test` or `msc4dnc`, then smoke-tests it |
| Release | `release.yaml` | Manual, from `main` | `ubuntu-latest` (and the runners of the workflows it calls) | Not a check: tests, builds and deploys the head of `main` to `m4d-test`, then to `msc4dnc` |

"Callable" means the workflow has a `workflow_call` trigger, so another workflow can run it as a
job. Release calls them. A caller has to grant the permissions the called workflow uses
(`actions: read` for E2E, `checks` and `pull-requests` for CI-CLIENT, `id-token: write` for
Deploy).

The PR checks' job names (`Server build and test`, `Client build and test`, `DCO sign-off`) are
the required checks in the `main` ruleset, so renaming one blocks every PR until the rule is
changed too.

**Docs-only changes skip the builds.** CI-SERVER and CI-CLIENT each start with a `Check changed
paths` job. When a PR (diffed as its merge commit against `main`) or a push to `main` changes
only files under `architecture/`, the build job is skipped. A job skipped by its `if` counts as
passing for a required check, whereas a `paths-ignore` filter on the trigger would leave the
check waiting forever and block the PR. The build still runs if the path check fails, and it
always runs for manual runs and when Release calls the workflow. DCO runs on every PR.

### CI-SERVER

- **Warning-clean build.** `-warnaserror` turns every compiler or analyzer warning into a
  failure, which is how the "server build must stay warning clean" rule in `CLAUDE.md` is
  enforced. Restore runs as a separate step so that NuGet audit advisories (NU1901 to NU1904),
  which appear when a CVE is published against an unchanged dependency, can't fail an unrelated
  PR at build time.
- **Tests.** Runs every test project in `music4dance.sln` except `SelfCrawler`, which needs a
  browser and a running site. (The Page index and Error check workflows each run specific
  `SelfCrawler` tests.) Results are written as `.trx` to `./TestResults` but aren't uploaded or published.
- Runs on Windows. The client is not built here; the server build doesn't need it.

### CI-CLIENT

All steps after the line-ending check run in `m4d/ClientApp/`:

1. **Line endings.** `scripts/verify-line-endings.ps1 -FailOnIssues` checks git-tracked text
   files (by extension: `.cs`, `.ts`, `.vue`, `.md`, `.json`, `.yml` and so on) against the
   `.gitattributes` rules: LF for `.yml`/`.yaml` and everything under `m4d/ClientApp/`, CRLF for
   the rest,
   and no stray `0x1A` marker bytes. It enumerates tracked files (`git ls-files`) rather than
   walking the disk, so local and CI runs agree.
2. **Install.** Node 22, Yarn via Corepack.
3. **`yarn lint:ci`** = `eslint src --max-warnings 0`. Unlike `yarn lint`, it doesn't auto-fix,
   and any warning fails the job.
4. **`yarn build`** = `yarn type-check && yarn build-only` (`vue-tsc --build --force`, then
   `vite build`). There is no separate type-check step; this is it.
5. **`yarn run test:ci`** = `vitest run` with a JUnit reporter writing `reports/junit.xml`. The
   XML is uploaded as the `junit-results` artifact and published by
   `EnricoMi/publish-unit-test-result-action`, which posts a results comment on PRs (hence the
   job's `pull-requests: write` permission).

### DCO

Walks `git rev-list base..head` for the PR and fails, with one error per commit, if any commit
message lacks a line matching `^Signed-off-by: .+ <.+>$`. The failure message points at
`git commit --amend -s` and `git rebase --signoff`. The policy and the certificate text are in
`CONTRIBUTING.md`; `CLAUDE.md` requires the trailer on commits made by agents too.

### E2E

A `check-activity` job asks the Actions API whether an earlier E2E run already passed
Playwright on the same commit. On a nightly run, the `playwright` job is skipped if one did, and
runs otherwise; a manual run always runs it. A failed run doesn't count as tested, so a broken
commit keeps failing nightly until it's fixed. Comparing commits replaced an older "any commits
in the last 24 hours" check, which could miss a commit when two scheduled runs started more than
24 hours apart (GitHub starts them anywhere from about 13:30 to 20:00 UTC, not at the 10:00 in
the cron line).

`playwright` builds the client, builds `m4d.Sandbox` in **Debug** (because Playwright's
`webServer` runs `dotnet run` with no configuration flag), installs Chromium, runs `yarn test` in
`e2e/`, and uploads `e2e/playwright-report/` for 14 days. In CI the suite also writes
`e2e/results.json`, and the job fails if no test actually ran (everything skipped), since
Playwright itself only fails when it finds no tests at all.

A job skipped by `if:` shows as green, so a skipped Playwright job looks like a pass. Two things
keep that from hiding a broken run: `check-activity` writes the reason for its decision to the run
summary (with a link to the run that already tested the commit), and a final `verify` job fails
the run if `check-activity` errored, or said to run and `playwright` didn't succeed. It is
deliberately not a PR check yet. See
[playwright-e2e-testing](../dev-testing/playwright-e2e-testing.md) for the suite and the
promotion plan.

### Page index

Runs the `SelfCrawler` indexer against `https://msc4dnc.azurewebsites.net`, headless, to
refresh the `pages` index behind site search. It runs in two steps, with the Azure sign-in
between them: `Indexer.Crawl` crawls and saves the JSON without Azure access, then
`Indexer.LoadAndStore` checks it against the index and updates the index. The sign-in rests on
GitHub's OIDC token, which lasts only minutes, so it comes after the build and the crawl rather
than before. The checks run before anything is written, so a broken crawl fails the run and
leaves the index as it was. Both test steps pass `RunConfiguration.TreatNoTestsAsError=true`,
so a renamed test fails the run instead of matching nothing and passing. The crawl
(or the rejected crawl) is uploaded as the `page-index` artifact for 90 days. How the index and
the checks work is in [search/page-search](../search/page-search.md); running it by hand is in
[runbooks/refresh-page-index](../runbooks/refresh-page-index.md).

- **Azure access.** The job runs in the `page-index` GitHub environment, which can deploy from
  `main` only and holds two variables (not secrets), `AZURE_CLIENT_ID` and `AZURE_TENANT_ID`.
  `azure/login` exchanges the job's OIDC token for the user-assigned managed identity
  `m4d-page-indexer` (resource group `m4d-Web`), whose federated credential accepts only
  `repo:music4dance/music4dance:environment:page-index`. Its one role is Search Index Data
  Contributor on the Free tier `m4d` Search service, which holds only the `pages` index, so it
  can't reach the song indexes, the database or the App Service. It signs in with
  `allow-no-subscriptions`, since it has no subscription role.
- **Failures.** GitHub emails whoever last changed the workflow's schedule when a scheduled run
  fails. Selenium Manager fetches the ChromeDriver that matches the runner's Chrome (no driver
  package is pinned); if Chrome fails to start, the Chrome version step shows what was there.
- **The schedule can stop.** GitHub disables scheduled workflows in a public repository after 60
  days with no repository activity, and says so only by email. Re-enable it from the Actions
  tab.

### Error check

Runs `ErrorChecker.CheckDeployedSiteForErrors` headless against the site chosen when it's
started: `test` (`https://m4d-test.azurewebsites.net`, the default) or `production`
(`https://msc4dnc.azurewebsites.net`, since Cloudflare's Bot Fight Mode blocks `www`). It fails if
Chrome's console logs anything not in the checker's known-messages list, or if a page's
`#body-content` is empty. It loads:

- the site map, and the pages on it marked `Crawl` (content, also in site search) or `Check`
  (tools, forms and lists that stay out of site search) in `SiteMapInfo.LoadCategories`, plus every
  dance page. Saved Searches and Profile have neither: the checker isn't signed in, so it would
  only see the login page.
- one song, artist and album page, found by following links from the song list, so no id is
  hard-coded. The song page has to name the song, and the other two have to list songs.

To check a new page, add it to the site map with one of the two flags.

It reads the log two seconds after each page loads, so a slower failure is reported against the
next page, or missed on the last one. The failed pages and their messages are in the test step's
log. It needs no Azure access or secrets.

- **Ad scripts can't fail it.** A console message from an ad or old-browser notice host
  (`SelfCrawler/ThirdPartyLogs.cs`) is written to the log as ignored. Every other host counts,
  so a broken CDN asset fails the run.
- **It stays out of the statistics.** Google Tag Manager and Analytics are blocked in the
  browser. The browser's own bot check (`navigator.webdriver`) records no page views, and
  `SpiderManager.OwnToolFragments` keeps its `m4d-error-checker` user agent out of the search
  log. The app being checked has to include that list.

Release runs it after each of its deploys. After a deploy by hand, run it from the Actions tab
(or `gh workflow run error-check.yaml -f site=production`). The test site
is on the F1 plan, so the first page can be slow while the app starts, and repeated runs count
against the plan's daily CPU quota.

### Deploy

Deploys to one site, `test` or `production`. Run by hand from `main` (Actions, Deploy, Run
workflow, or `gh workflow run deploy.yaml -f environment=test -f commit=<sha>`), it builds the
commit first; Release calls it with a package it has already built. It refuses any ref but
`main`. The `commit` input, a full SHA, picks the code to build and defaults to the head of
`main`. For the test site it can be a contributor's pull request commit, which must be read
first, because the deployed app can reach shared production resources (see
[Before giving anyone else write access](#before-giving-anyone-else-write-access)). Production
refuses a commit that isn't on `main` and waits for its environment's reviewer.

- **`check`** refuses the wrong ref, an unknown site or a malformed SHA, and for production
  asks the GitHub API whether `main` contains the commit.
- **`build`** (by hand only) runs Build package: it checks out the commit with no stored token,
  builds the client and checks for `wwwroot/vclient/.vite/manifest.json`, builds and publishes
  `m4d/m4d.csproj` (framework-dependent, `linux-x64`, stamped with the commit through
  `SourceRevisionId`), zips the publish folder, checks the zip and uploads it as the `package`
  artifact. The job has no Azure access, so code from a pull request never runs where it could
  reach Azure. The `dotnet build` before the publish is needed: `m4d.csproj`'s `assets` target
  copies the icon fonts and vendor scripts into `wwwroot` during the build, too late for that
  build's own content list. The zip is uploaded rather than the folder, because
  `upload-artifact` skips hidden folders such as `wwwroot/vclient/.vite`.
- **`deploy`** runs in the `test` or `production` environment, with no checkout. It signs in as
  that environment's managed identity and writes, before the deploy, any app setting (including
  `M4D_DATA_ROOT` and `WEBSITE_RUN_FROM_PACKAGE=1`), runtime stack, startup command or health
  check path that differs, all the app settings in one write, so that nothing restarts the app
  once it's on the new package and an ordinary deploy writes nothing. Then it deploys the zip
  with `azure/webapps-deploy`, stops and starts the app if Run From Package was just switched
  on, and runs the same smoke test as the Azure pipeline. A `concurrency` group per environment
  keeps two deploys from overlapping, whether they come from Release or from a run by hand.
- **Azure access.** Each environment can deploy from `main` only and holds the variables
  `AZURE_CLIENT_ID`, `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID`. They name a user-assigned
  managed identity in `m4d-Web` whose federated credential accepts only
  `repo:music4dance/music4dance:environment:<name>`, and whose one role is Website Contributor on
  that environment's app: `m4d-deploy-test` on `m4d-test`, `m4d-deploy-prod` on `msc4dnc`. Both
  apps have SCM basic auth turned off, so the deploy reaches Kudu with the identity's token.
- **Approval.** `production` requires a review from the owner before the deploy job starts,
  whether the run is a release or by hand; `test` has none.
- **Rollback** is a run by hand with the last good commit as `commit`; see
  [runbooks/deploy](../runbooks/deploy.md#rollback).

### Release

Started by hand from `main` (Actions, Release, Run workflow, or `gh workflow run release.yaml`);
it releases the head of `main` and refuses any other ref. One release runs at a time.

```text
check --+-- Server tests (CI-SERVER) --+
        +-- Client tests (CI-CLIENT) --+
        +-- Playwright (E2E) ----------+--> Test site: deploy --> error check
        +-- Build package -------------+                              |
                                                           [production approval]
                                                                      v
                       Production: deploy --> error check --> alert on failure
```

- **Tests first.** CI-SERVER, CI-CLIENT and E2E run again on the commit, in parallel with the
  build: each pull request passed the unit tests, but the squash commit a merge creates is only
  tested after it lands, and E2E is nightly. A failure stops the release before anything is
  deployed.
- **One package.** Build package runs once, and both deploys use its zip. Everything that
  differs between the sites is an app setting that Deploy writes.
- **Checks.** Each deploy runs its smoke test, then the [Error check](#error-check) runs on that
  site. Production waits until the test site's check has passed and its reviewer has approved.
- **Alert.** If the production deploy or the production error check fails, the `alert` job opens
  an issue, assigned to whoever started the release, that links to the run. A failed check
  doesn't undo the deploy, so this is how it gets noticed. The repository is public, so the issue
  quotes no logs. A rejected approval opens no issue, since nothing changed on production: the
  job checks whether the production deploy job ran any steps. Outages between releases are
  [site-monitoring-and-alerting](../plans/site-monitoring-and-alerting.md)'s job.
- **The test site is overwritten**, including a contributor's branch being tried there.

Why it's built this way:

- **All in GitHub Actions.** The tests were already there, Azure sign-in needs no stored secret,
  and a release is one run and one log. The alternatives were moving the tests to Azure
  Pipelines, or having GitHub queue the Azure pipeline with a stored Azure DevOps token.
- **An issue for alerts**, rather than GitHub's failure email (easy to miss) or an email service
  (more access and code).
- **Manual rollback.** The app applies EF migrations at startup, and an older build doesn't undo
  them.

Limits to keep in mind:

- **The tests don't cover everything.** Playwright runs against `m4d.Sandbox` (in-memory database
  and search), so SQL migrations, Azure Search and configuration are first exercised on
  `m4d-test`.
- **A flaky check blocks a release.** The Error check reads the console two seconds after each
  page loads, so a slow error can be blamed on the next page.
- **The test site is on the F1 plan**, with a daily CPU quota and a slow cold start. If that
  fails releases for no real reason, first move `m4d-test` onto production's B2 plan
  (`m4dweb-linux`), which costs nothing extra but shares its CPU and memory; B1 is the other
  choice.

### Other automation (repository settings, no workflow file)

These run as GitHub-managed dynamic workflows and have nothing in `.github/workflows/`:

- **Dependabot security updates** are enabled. There is no `.github/dependabot.yml`, so there are
  no scheduled version-update PRs; Dependabot opens PRs only for security advisories (in practice
  `npm_and_yarn` bumps in `m4d/ClientApp`). Routine upgrades are done by hand, with the
  `update-nuget` and `update-yarn` skills in `.claude/skills/` or
  `scripts/upgrade-packages.ps1`.
- **Automatic Dependency Submission (NuGet)** feeds the dependency graph on every push.
- **Secret scanning** with push protection is enabled.
- **Copilot code review** and the Copilot coding agent are enabled.

## The `main` branch rules

`main` has no classic branch protection. It's governed by one repository ruleset,
`main-default`, which:

- requires a pull request with **one approving review**;
- allows **squash merge only**, and requires linear history;
- blocks deleting the branch;
- requires the status checks `Server build and test`, `Client build and test` and
  `DCO sign-off`, from GitHub Actions, to pass (since 2026-12-27). The branch doesn't have to be
  up to date with `main` first;
- lets organization admins bypass it.

All three run on every PR to `main`, with no path filter, so none of them can stay pending.

Because merges are squashes, `main` gets one commit per PR. That commit's message is built from
the PR, so the DCO check, which only looks at the PR's own commits, says nothing about whether
the squash commit on `main` carries a sign-off.

## Before giving anyone else write access

Today the only collaborator is the owner, an admin (checked 2026-12-27). Contributors fork and
open PRs, but can't approve, merge or run a workflow. Several safeguards rely on that and stop
holding once someone else gets write access (or more), so check this list first:

- **Approvals.** The ruleset asks for one approving review, and with one maintainer that review
  is always the owner's. A second person with write access can approve a PR the first one wrote,
  including one from an outside contributor. Consider requiring review from code owners, or
  limiting who can approve, before relying on the approval.
- **Running the Deploy or Release workflow.** Anyone with write access can start a `workflow_dispatch` run
  from `main`, and the `test` environment has no required reviewers, only the `main` branch
  policy. The `commit` input can name a PR's commit, and that code then runs on `m4d-test`. The
  build job's lack of Azure access doesn't contain it: the deployed app runs as `m4d-test`, with
  `ASPNETCORE_ENVIRONMENT=Staging`, and that reaches the shared App Configuration store, the
  `music4dance` Key Vault, the shared SQL server, and the Search service that also holds
  `SongIndexProd`. So a PR's code must be read before it's deployed to `m4d-test`, the same as
  before it's merged. Before widening access, add required reviewers to the `test` environment,
  and either limit the `commit` input to commits on `main` or give `m4d-test` its own identity,
  secrets and data with no path to production (see
  [contributor-test-environments](../dev-testing/contributor-test-environments.md)).
- **The Page index workflow** runs against production in the `page-index` environment, which
  also has only a branch policy. Anyone who can push to `main` or start the workflow can run it.
- **Production deploys.** The `production` environment requires a review from the owner, with
  self-review allowed, since there is no one else. Its reviewer list is the place to decide who
  can ship; consider turning on "prevent self-review" once there are two reviewers.
- **Admin bypass.** Organization admins can bypass the `main` ruleset, so making someone an admin
  also lets them push to `main` without a PR or the required checks.

## The Azure DevOps pipeline (fallback)

Release and Deploy replaced it for ordinary deploys. It stays, unchanged, until a few releases
have gone well, and it's still the only way to deploy self-contained or to turn Run From Package
off.

`azure-pipelines.yml` builds the client (`yarn build`) before the server so that Vite's output in
`m4d/wwwroot/vclient` is included when `m4d/m4d.csproj` is published, then publishes for
`linux-x64` and deploys with `AzureWebApp@1`. Publishing is pinned to `m4d/m4d.csproj` so the
`m4d.Sandbox` stub host can never be deployed. The steps, deployment modes and the app settings
it sets are described in [hosting-and-identity § Deployment](hosting-and-identity.md#deployment).

Things worth knowing that aren't covered there:

- **Parameters, not variables.** `environment` (`test` default, or `production`),
  `deploymentMode` (`framework-dependent` default, or `self-contained`) and `runFromPackage` (on
  by default) are runtime `parameters`. Compile-time `${{ if }}` blocks turn them into the `appName`,
  `aspnetEnvironment`, `searchIndex`, `searchIndexVersion` and `useSelfContained` variables, so
  defining pipeline variables with those names in the Azure DevOps UI breaks the selection. The
  Run From Package settings step also sets `runFromPackageSwitched` at run time, which decides
  whether the stop-and-start step runs.
- **No tests, no warning gate.** The pipeline runs `dotnet build --configuration Release` without
  `-warnaserror` and runs no tests. It trusts that the commit being deployed already passed
  GitHub CI.
- **No trigger section.** The file declares no `trigger:` or `pr:`. Deploys are run by hand per
  the runbook. Whether Azure DevOps also queues runs on push (its default for a YAML file with
  no `trigger:`) depends on the pipeline's trigger settings in the Azure DevOps UI, which aren't
  in the repo and weren't checked for this doc.
- **No approvals or slots.** There are no Azure DevOps environments, approval checks or
  deployment slots in the YAML (the production approval is GitHub's, in the `production`
  environment, so a production run here skips it). Production is deployed in place, and `test` and `production` are
  separate App Services rather than slots of one app.
- **Search index version** is hard-coded per environment (`searchIndexVersion: "3"` for both),
  so a schema bump is a pipeline edit; see
  [search-index-breaking-migration](../runbooks/search-index-breaking-migration.md).

## From PR to production

1. **Branch and PR.** Contributors fork and open a PR against `main` (see `CONTRIBUTING.md`);
   maintainers branch in the main repo. Every commit is signed off.
2. **PR checks.** CI-SERVER, CI-CLIENT and DCO run. They need no secrets, so they behave the same
   for forks. A PR that changes only `architecture/` skips the server and client builds.
3. **Review and merge.** One approval, squash merge.
4. **Post-merge.** CI-SERVER and CI-CLIENT run again on the push to `main`. E2E runs that night.
5. **Release.** Run the [Release](#release) workflow. It tests the head of `main`, deploys it to
   `m4d-test` and checks it, then waits for approval, deploys the same package to `msc4dnc` and
   checks that. To try something on the test site only, run Deploy with `environment: test`. A
   contributor who wants their PR on the test site asks in the PR; see
   [contributor-test-environments](../dev-testing/contributor-test-environments.md).
6. **Rollback.** Run Deploy by hand on the last good commit. Details in
   [runbooks/deploy](../runbooks/deploy.md#rollback).

There's no version number, tag or release branch. A release is "the commit that was last
deployed". The record of what's live is the repository's deployments for each environment
(the `production` and `test` environment pages), and `/api/health`, which names the build.

## Future improvements

- **Continuous deployment** (on hold indefinitely, decided 2026-12-28). Add
  `push: branches: [main]` to `release.yaml` and drop the production approval. That approval is
  the `production` environment's reviewer, which hand-run Deploy runs share, so removing it also
  ungates them; decide first whether they should keep a gate of their own. Also before that,
  expect a run of manual releases with no false failures, decide how schema and search index
  changes are held back, and revisit E2E's skip check, which looks at earlier E2E runs.
- **Retire the Azure pipeline** after a few good releases: delete `azure-pipelines.yml`, the
  `m4d-release` service connection, and the Azure DevOps sections of
  [provision-app-service](../runbooks/provision-app-service.md) and other docs. First decide
  whether self-contained deploys and turning Run From Package off are still needed, since only
  the Azure pipeline does them.
- **Try the release alert.** It hasn't fired yet. Rejecting an approval should open no issue; a
  failed production error check should open one.
- **Run the read-only Playwright tests** (`song-links`, per the
  [deploy runbook](../runbooks/deploy.md#verification)) against each deployed site, alongside the
  Error check.
- **Partner API pipeline.** `m4d-api` code deploys still run from `m4d-api/infra/deploy.ps1`;
  see [partner-api-deploy-pipeline](../plans/partner-api-deploy-pipeline.md).
- **Explicit `trigger: none`** in `azure-pipelines.yml`, so its manual-only intent doesn't depend
  on UI settings.
- **Promote E2E to a PR check** once it has proven stable (the comment in `e2e.yaml` and
  [playwright-e2e-testing](../dev-testing/playwright-e2e-testing.md) track this).
- **Publish server test results.** CI-SERVER writes `.trx` files but doesn't upload them, so a
  failure has to be read from the raw log. CI-CLIENT already publishes its JUnit results.
- **Yarn global folder path.** The pipeline sets it to
  `$(Agent.BuildDirectory)\Yarn\Berry`, with Windows separators, on an Ubuntu agent. It works,
  but the path is not what it looks like.

## History

- 2020-03 (Azure DevOps PR 21): First Azure Pipelines CI.
- 2025-06 (#5): GitHub Actions CI-SERVER and CI-CLIENT added for PRs ("CI/Gated Checkin").
- 2025-11 (#79): Line-ending verification added to CI-CLIENT.
- 2025-12 (4c87c159): `azure-pipelines-deploy.yml` became the single `azure-pipelines.yml`, with
  runtime parameters for environment and mode. Tests were dropped from the deploy pipeline.
- 2026-01 (#97): Self-contained .NET 10 deployment with automatic app settings and startup command.
- 2026-06 (#185): CI-CLIENT runs the full `yarn build`, so type errors fail CI.
- 2026-06 (#201): Obsolete per-scenario pipeline YAML files removed.
- 2026-08 (#238, #244): Pipeline sets the App Service health check to `/health/ready`.
- 2026-08 (#250): DCO workflow and sign-off policy; pipeline publish pinned to `m4d/m4d.csproj`
  to keep `m4d.Sandbox` out of deploys.
- 2026-09 (#263, #264, #265, #269): E2E workflow, nightly and manual, skipped when nothing
  landed.
- 2026-09 (#294): `yarn lint:ci` gate in CI-CLIENT.
- 2026-09 (#295): `-warnaserror` in CI-SERVER, with restore split out.
- 2026-10-01: This doc created.
- 2026-11-28: Page index workflow, GitHub's first (and only) Azure access.
- 2026-12-26: Release pipeline phase 1: the test workflows became callable, the PR checks' jobs
  got distinct names, and the Error check can check production.
- 2026-12-27: The three PR checks became required on `main`. Release pipeline phase 2 (#523): the
  Deploy workflow deploys to `m4d-test` from GitHub. Phase 3: the Release workflow, production
  deploys from GitHub with an approval, and an issue when production fails.
- 2026-12-28: First release through to production, of c7e8dd55 (#528). Continuous deployment
  put on hold.
- 2026-12-28: CI-SERVER and CI-CLIENT skip their builds for changes only under `architecture/`.

## Related

- [hosting-and-identity](hosting-and-identity.md): environments, deployment modes, app settings, identity
- [runbooks/deploy](../runbooks/deploy.md): running a deployment, verification, rollback
- [runbooks/provision-app-service](../runbooks/provision-app-service.md): the `m4d-release` service connection's permissions
- [playwright-e2e-testing](../dev-testing/playwright-e2e-testing.md): the E2E suite
- [testing-patterns](../dev-testing/testing-patterns.md): what the server and client tests look like
- [contributor-test-environments](../dev-testing/contributor-test-environments.md): fork PRs and test-site deploys on request
- [search-index-breaking-migration](../runbooks/search-index-breaking-migration.md): changing `SEARCHINDEXVERSION`
