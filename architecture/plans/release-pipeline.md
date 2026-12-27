# Release Pipeline: one gated run from commit to production

**Type:** Plan
**Status:** Proposed
**Last verified:** 2026-12-26
**Code:** `azure-pipelines.yml`, `.github/workflows/`, `SelfCrawler/ErrorChecker.cs`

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
- `ci-server.yaml`, `ci-client.yaml`, `e2e.yaml`, `error-check.yaml`: add `workflow_call`, so
  PR, nightly and release runs share one definition. The caller has to grant the permissions
  they use (`actions: read` for E2E, `checks` and `pull-requests` for CI-CLIENT).
- `deploy.yaml`: reusable, takes the environment name and the package artifact.

The unit tests run again in the release because `main` has no required status checks, so a red
commit can be merged.

### Running one step

`release.yaml` only calls other workflows, and each of those can be run from the Actions tab:

| Step | Workflow | Choices when run by hand |
| --- | --- | --- |
| Server tests, client tests, Playwright | `ci-server`, `ci-client`, `e2e` | Branch |
| Deploy, with its smoke test | `deploy` | Branch, `test` or `production`. With no package passed in, it builds one first |
| Error check | `error-check` | `test` or `production` |

A production deploy started by hand asks for the same approval and only runs from `main`.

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

- GitHub environments `test` and `production`, both limited to `main` (the standalone deploy
  workflow needs `test` to allow other branches).
- One managed identity per environment, with a federated credential naming that environment and
  **Website Contributor** on that one app. No secrets.
- `production` requires a reviewer, giving a "test is good, ship it" button, in releases and
  in deploys run by hand. Revisit for continuous deployment.
- One `concurrency` group per app, so two deploys never overlap.

### Error check

`ErrorChecker` only knows the test site. Changes needed:

- Take the site from `M4D_CRAWL_ROOT`, as the indexer does. For production use
  `https://msc4dnc.azurewebsites.net`, since Cloudflare's Bot Fight Mode blocks `www`.
- Keep the run out of production statistics. It presents itself as an ordinary Chrome, so
  exclude its `m4d-error-checker` tag from the usage log, and block the Google Tag Manager and
  Analytics hosts in the browser.
- Ignore or block other third-party errors, so someone else's script can't fail a release. Ads
  stay paused in a fresh browser (no consent cookie).
- Update the `CLAUDE.md` rule on running SelfCrawler to name this workflow.

The read-only Playwright tests (`song-links`, per the
[deploy runbook](../runbooks/deploy.md#verification)) can also run against each deployed site.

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

Run `deploy.yaml` by hand on the last good commit, or with that run's package artifact while
it's retained. Rollback should stay manual: the app applies EF migrations at startup, and an
older build doesn't undo them.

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

1. **Prepare.** Add CI-SERVER, CI-CLIENT and DCO as required checks on `main`. Make the four
   workflows callable. Parameterize the error check.
2. **Deploy to test from GitHub.** Identity, environment, `deploy.yaml`. Keep the Azure pipeline
   as the fallback and production path.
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
