# Release Pipeline: one gated run from commit to production

**Type:** Plan
**Status:** Partially implemented: phases 1 and 2 are done, and phase 3's workflows are in
place but no release has run yet
**Last verified:** 2026-12-27
**Code:** `.github/workflows/release.yaml`, `.github/workflows/deploy.yaml`,
`.github/workflows/build-package.yaml`, `azure-pipelines.yml`

A manually started pipeline that tests a commit, deploys it to `m4d-test`, checks it there,
deploys the same package to `msc4dnc`, checks production and opens an issue if that fails. It's
the step before continuous deployment, where a merge to `main` starts the same pipeline.

How it works is in [ci-cd-and-release § Release](../infrastructure/ci-cd-and-release.md#release)
and [§ Deploy](../infrastructure/ci-cd-and-release.md#deploy); running it is in
[runbooks/deploy](../runbooks/deploy.md). This plan keeps only what's left to do.

## Decisions

- **All in GitHub Actions** (option A of three). The tests were already there, Azure sign-in
  needs no stored secret, and it's one run and one log. The alternatives were moving the tests to
  Azure Pipelines, or having GitHub queue the Azure pipeline with a stored Azure DevOps token.
- Production needs a manual approval for now: a required reviewer on the `production`
  environment.
- Every step stays runnable on its own, by hand, including a production deploy.
- Failures on production open an issue assigned to whoever started the release, rather than
  relying on GitHub's failure email or adding an email service.
- Rollback stays manual (a Deploy run on the last good commit): the app applies EF migrations at
  startup, and an older build doesn't undo them.
- If the F1 plan gets in the way of test deploys, consider moving `m4d-test` onto production's
  B2 plan (`m4dweb-linux`) before paying for B1.

## Phases

1. **Prepare.** Done (2026-12-26 and 27): the test workflows are callable, the error check can
   check production, and the three PR checks are required on `main`.
2. **Deploy to test from GitHub.** Done (#523, 2026-12-27): `deploy.yaml`, the `test`
   environment and the `m4d-deploy-test` identity. Deploys of a new commit and of the commit
   already live both wrote no settings, and a new build served song lists about a minute after
   the deploy. A redeploy polled about once a second (run 52229371947) got a 200 on all 240
   requests.
3. **Production and release.** Built (2026-12-27): `release.yaml`, `build-package.yaml`, the
   `production` choice in `deploy.yaml`, the `production` environment with the owner as required
   reviewer, the `m4d-deploy-prod` identity, and the alert. Still to do:
   - Run a release end to end, and check that the first production deploy from GitHub writes no
     settings (if it does, the values in `deploy.yaml` differ from what `azure-pipelines.yml`
     left on `msc4dnc`, and the app restarts once).
   - Try the alert once, for example by rejecting an approval (no issue should open) and by a
     run whose production error check fails.
   - After a few good releases, delete `azure-pipelines.yml` and the `m4d-release` service
     connection, and the Azure DevOps sections of
     [provision-app-service](../runbooks/provision-app-service.md) and the docs that mention it.
     Before that, decide whether self-contained deploys and turning Run From Package off are
     still needed; only the Azure pipeline does them.
4. **Continuous deployment.** Add `push: branches: [main]` to `release.yaml` and drop the
   approval. Before that, expect a run of manual releases with no false failures, and decide how
   schema and search index changes are held back. E2E's skip check looks at earlier E2E runs, so
   it needs a look too.

## Risks

- **The test site is on the F1 plan**, with a daily CPU quota and a slow cold start. A deploy
  plus an error check on every release may exhaust it and fail releases for no real reason.
  Watch it over the first releases. The first option is to move `m4d-test` onto `m4dweb-linux`,
  which costs nothing extra but shares production's CPU and memory; B1 is the other.
- **The tests don't cover everything.** Playwright runs against `m4d.Sandbox` (in-memory
  database and search), so SQL migrations, Azure Search and configuration are first exercised on
  `m4d-test`.
- **A flaky check blocks releases.** The error check reads the console two seconds after load,
  so a slow error can be blamed on the next page.

## Ideas not done yet

- Run the read-only Playwright tests (`song-links`, per the
  [deploy runbook](../runbooks/deploy.md#verification)) against each deployed site, alongside the
  error check.

## Related

- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md)
- [hosting-and-identity](../infrastructure/hosting-and-identity.md#deployment)
- [playwright-e2e-testing](../dev-testing/playwright-e2e-testing.md)
- [site-monitoring-and-alerting](site-monitoring-and-alerting.md): outages between releases
