# Release Pipeline: one gated run from commit to production

**Type:** Plan
**Status:** Partially implemented: phase 1 is done; phase 2's workflow and Azure access are in
place but not yet proven on `m4d-test`
**Last verified:** 2026-12-27
**Code:** `azure-pipelines.yml`, `.github/workflows/`, `.github/workflows/deploy.yaml`,
`SelfCrawler/ErrorChecker.cs`

A manually started pipeline that tests a commit, deploys it to `m4d-test`, checks it there,
deploys the same package to `msc4dnc`, checks production and sends an alert if that fails. It's
the step before continuous deployment, where a merge to `main` starts the same pipeline.

How things work today is in [ci-cd-and-release](../infrastructure/ci-cd-and-release.md).

## The pipeline

```text
start by hand (main only)
  |
  +-- server tests --+
  +-- client tests --+--> build package (once)
  +-- Playwright ----+          |
                                v
                     deploy m4d-test --> smoke test --> error check
                                                             |
                                                       [approval]
                                                             v
                     deploy msc4dnc  --> smoke test --> error check --> alert on failure
```

## Decisions

- Production needs a manual approval for now.
- Every step stays runnable on its own, by hand, including a production deploy.
- If the F1 plan gets in the way of test deploys, consider moving `m4d-test` onto production's
  B2 plan (`m4dweb-linux`) before paying for B1.

## Options

The split is the problem: the tests are in GitHub Actions and the deploy is in Azure DevOps.

| | A. All in GitHub Actions | B. All in Azure Pipelines | C. GitHub drives, Azure deploys |
| --- | --- | --- | --- |
| What moves | The deploy | Playwright, error check, unit tests | Nothing. GitHub queues the Azure pipeline and waits |
| Pros | Tests are already there and can be reused as they are. One run, one log. Azure sign-in without stored secrets (already proven by the Page index workflow). Free for a public repository | The deploy, which is tuned and has had recent outage fixes, is left alone | Smallest first step. The deploy is left alone |
| Cons | The deploy has to be ported and proven again | Test definitions are either duplicated (PR checks stay on GitHub) or PR checks move too, which is worse for fork contributors | Needs a stored Azure DevOps token that expires. Two logs per release. Test and production are separate Azure runs that each build, unless the pipeline is restructured anyway |
| Path to continuous deployment | Add a `push` trigger | Add a trigger, after gating on GitHub's checks | Possible, but keeps every weakness above |

**Recommendation: A.** The only real cost is porting one pipeline file, and most of it is bash
that moves unchanged. Options B and C avoid that cost but leave two systems to keep in step.

## Design (option A)

### Workflows

- `release.yaml`: `workflow_dispatch`, refuses any ref but `main`. It calls the other workflows
  and the deploy workflow below.
- `ci-server.yaml`, `ci-client.yaml`, `e2e.yaml`, `error-check.yaml`: already callable, so PR,
  nightly and release runs share one definition.
- `deploy.yaml`: reusable, takes the environment name and the package artifact. Run by hand,
  it takes a `commit` input instead and builds that commit, in a job with no Azure access.

The unit tests run again in the release. `main` now requires them to pass on each pull request,
but the squash commit a merge creates is tested only after it lands, and nothing stops a
release when that run fails.

### Running one step

`release.yaml` only calls other workflows, and each of those can be run from the Actions tab:

| Step | Workflow | Choices when run by hand |
| --- | --- | --- |
| Server tests, client tests, Playwright | `ci-server`, `ci-client`, `e2e` | Branch |
| Deploy, with its smoke test | `deploy` | `test` or `production`, and the commit to build (default: the head of `main`) |
| Error check | `error-check` | `test` or `production` |

A deploy by hand is always started from `main`; the `commit` input picks the code, which can be
a contributor's pull request for `test`. A production deploy asks for the same approval and
refuses a commit that isn't on `main`.

### Build once

Build the zip in one job and deploy that same file to both sites. Everything that differs
between them is already an app setting. Upload the **zip**, not the publish folder:
`upload-artifact` skips hidden folders by default, which would drop
`wwwroot/vclient/.vite/manifest.json`, the file whose absence took production down on
2026-12-26.

### Porting the deploy

All of these carry over from `azure-pipelines.yml`:

| Today | In GitHub |
| --- | --- |
| Client build check, package check | The same bash |
| Run From Package settings, stop and start, health check path | The same `az` bash after `azure/login` |
| `AzureWebApp@1` with app settings and startup command | `azure/webapps-deploy`, then `az` to set the settings and startup command |
| Smoke test (commit in `/api/health`, then a song search) | The same bash |

`azure/webapps-deploy` may not upload the package the same way `AzureWebApp@1` does, and each
separate settings write restarts the app. Prove on `m4d-test` that a Run From Package deploy
still has no downtime and that unchanged settings aren't rewritten.

### Azure access and environments

- GitHub environments `test` and `production`, both limited to `main`.
- One managed identity per environment, with a federated credential naming that environment and
  **Website Contributor** on that one app. No secrets.
- `production` requires a reviewer, giving a "test is good, ship it" button, in releases and
  in deploys run by hand. Revisit for continuous deployment.
- One `concurrency` group per app, so two deploys never overlap.

### Error check

The [Error check](../infrastructure/ci-cd-and-release.md#error-check) workflow takes the site to
check, so the release calls it once per site. The read-only Playwright tests (`song-links`, per
the [deploy runbook](../runbooks/deploy.md#verification)) can also run against each deployed
site.

### Alert when production fails

A failed check doesn't undo the deploy, so someone has to hear about it.

| Choice | Pros | Cons |
| --- | --- | --- |
| GitHub's own failure email | Nothing to build | Goes only to whoever started the run; easy to miss among other notifications |
| A job that opens an issue assigned to the owner (recommended) | No secrets; stays open until dealt with; works unchanged when merges start releases | Public, so it should link to the run and not quote logs |
| Email through Azure Communication Services or the admin action group | Same inbox as the other alerts | Needs another role for the identity and more code; ACS Email is being retired |

This covers release time only. Outages between releases are
[site-monitoring-and-alerting](site-monitoring-and-alerting.md)'s job.

### Rollback

Run `deploy.yaml` by hand from `main` with the last good commit as its `commit` input.
Rollback should stay manual: the app applies EF migrations at startup, and an older build
doesn't undo them.

## Risks

- **The test site is on the F1 plan**, with a daily CPU quota and a slow cold start. A deploy
  plus an error check on every release may exhaust it and fail releases for no real reason.
  Watch it over the first releases. The first option is to move `m4d-test` onto `m4dweb-linux`,
  which costs nothing extra but shares production's CPU and memory; B1 is the other.
- **The tests don't cover everything.** Playwright runs against `m4d.Sandbox` (in-memory
  database and search), so SQL migrations, Azure Search and configuration are first exercised on
  `m4d-test`.
- **A release overwrites the test site**, including a contributor's branch being tried there.
- **A flaky check blocks releases.** The error check reads the console two seconds after load,
  so a slow error can be blamed on the next page.

## Phases

1. **Prepare.** Done: the four workflows are callable, the error check can check production,
   and `Server build and test`, `Client build and test` and `DCO sign-off` are required checks
   in the `main-default` ruleset (2026-12-27).
2. **Deploy to test from GitHub.** Keep the Azure pipeline as the fallback and production path.
   Done (2026-12-27):
   - The managed identity `m4d-deploy-test` (resource group `m4d-Web`), with a federated
     credential for `repo:music4dance/music4dance:environment:test` and Website Contributor on
     `m4d-test` only.
   - The GitHub environment `test`, limited to `main`, with the variables `AZURE_CLIENT_ID`,
     `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID`.
   - `deploy.yaml`, started by hand, with only `test` to choose from. It builds in one job with
     no Azure access, then deploys the zip in a second job that signs in as the identity.

   Still to do, after it merges (a manual workflow only runs from `main`):
   - Run it on the head of `main`, and again on a commit already live, and check that an
     ordinary deploy writes no settings and has no downtime (poll the site once a second, as
     for the 2026-11-02 measurement in
     [hosting-and-identity](../infrastructure/hosting-and-identity.md#run-from-package)), and
     that `/home/data/SitePackages/packagename.txt` names the new zip.
   - Run it on a pull request's commit, after reading the code: on `m4d-test` it runs with
     access to shared production resources (see
     [ci-cd-and-release](../infrastructure/ci-cd-and-release.md#before-giving-anyone-else-write-access)).

   Choices made while building it, for phase 3 to revisit:
   - Framework-dependent only, and Run From Package always on. Self-contained deploys and
     turning Run From Package off stay with `azure-pipelines.yml` until it's deleted.
   - It writes the app settings (Run From Package's included), runtime stack, startup command
     and health check path before the deploy, only those that differ, in at most two writes.
     `AzureWebApp@1` writes them after the deploy, where a write can restart the app again just
     after it has started on the new package.
   - A PR's commit can be deployed to `test` by anyone who can run workflows. That's safe only
     while the owner is the only one who can; the list of what to change before that stops
     being true is in
     [ci-cd-and-release](../infrastructure/ci-cd-and-release.md#before-giving-anyone-else-write-access).
   - It has no `workflow_call` trigger yet. Phase 3 adds one, with an input for a package
     already built, so a release builds once.
3. **Production and release.** Add `release.yaml`, the production checks and the alert. After a
   few good releases, delete `azure-pipelines.yml` and the `m4d-release` service connection.
4. **Continuous deployment.** Add `push: branches: [main]` to `release.yaml` and drop the
   approval. Before that, expect a run of manual releases with no false failures, and decide how
   schema and search index changes are held back.

## Docs to update when it ships

- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md),
  [hosting-and-identity](../infrastructure/hosting-and-identity.md#deployment),
  [runbooks/deploy](../runbooks/deploy.md),
  [provision-app-service](../runbooks/provision-app-service.md)
- [partner-api-deploy-pipeline](partner-api-deploy-pipeline.md): it chose Azure DevOps to match
  the web app, so under option A it should target GitHub Actions too.

## Related

- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md)
- [playwright-e2e-testing](../dev-testing/playwright-e2e-testing.md)
