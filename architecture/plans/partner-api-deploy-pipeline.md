# Partner API Deploy Pipeline

**Type:** Plan
**Status:** Proposed (deferred: `deploy.ps1` works, other priorities first)
**Last verified:** 2026-12-27
**Code:** `m4d-api/infra/deploy.ps1`, `.github/workflows/deploy.yaml`

Move routine `m4d-api` code deploys from `m4d-api/infra/deploy.ps1` into a GitHub Actions
workflow, the same way the web app deploys. (This plan first chose Azure DevOps, to match the
web app; the web app's deploys moved to GitHub on 2026-12-27.) Infrastructure deploys stay in the script.

## Why

Today every API release is a local `deploy.ps1` run. That works, but:

- There's no shared record of what's live. The web app's record is its GitHub environments'
  deployment history; the API's is whatever the last person to run the script deployed from their working tree.
- A local run deploys whatever is checked out, including uncommitted changes. A pipeline
  deploys a commit.
- Releasing the API needs Azure CLI, a signed-in account with rights on the function app, and
  PowerShell 7. A workflow needs only permission to run it.

## What stays in the script

`deploy.ps1` does two jobs, and only one belongs in a pipeline.

| Job | Steps | Rights needed | How often | Where it runs |
| --- | --- | --- | --- | --- |
| Infrastructure | Resource group, `main.bicep`, Search Index Data Reader on the index behind the alias | Owner (or Contributor plus User Access Administrator): it creates role assignments | Rare: infrastructure changes, index version cutovers | `deploy.ps1` by hand, unchanged |
| Code | `dotnet publish`, zip deploy, `/v1/health` check | Deploy rights on the function app only | Every release | The new workflow |

Putting the infrastructure job in a workflow would mean giving an identity
Owner-level rights on the subscription, for something run a few times a year. That's not
worth it. The script's header already anticipates this split: `-SkipInfrastructure` "only needs
rights to deploy to the function app, which is what a pipeline would use."

## Design

A workflow, `deploy-api.yaml`, set up like the web app's `deploy.yaml` (see
[ci-cd-and-release § Deploy](../infrastructure/ci-cd-and-release.md#deploy)):

- **Manual, from `main` only,** with an `environment` choice (`test` or `production`) and an
  optional `commit`. The site maps to the app and resource group names: `m4d-api-test` or
  `m4d-api`. Each environment's app and resource group share one name.
- **Build job with no Azure access:** install the .NET 10 SDK, `dotnet publish
  m4d-api/m4d-api.csproj --configuration Release`, zip, upload.
- **Deploy job** in the GitHub environment: sign in with `azure/login` (OIDC), deploy with
  `Azure/functions-action`, which supports Flex Consumption, then curl
  `https://<defaultHostName>/v1/health` and fail the run on anything but 200. Get the host name
  with `az resource show`, as `deploy.ps1` does, because `az functionapp show` leaves it empty
  for Flex apps.
- **Separate from the web app's deploy.** Being able to deploy the API without touching the web
  app (and the other way round) is a goal of the standalone host (see
  [partner-api § Operations](../infrastructure/partner-api.md#operations)). It could join
  `release.yaml` later if changes that need both turn out to be common: the shared key format
  (`PartnerKeyFormat.cs`) or index field changes.

## Prerequisites

1. **Environments and identities.** Either new GitHub environments (`api-test`,
   `api-production`) with their own managed identities, or Website Contributor for
   `m4d-deploy-test` and `m4d-deploy-prod` on the matching function app. Separate ones keep each
   identity to one app, which is how the web app's are set up; reusing them shares the
   production approval. Do test first, and production only after a test run succeeds.
2. **Check whether Flex needs more.** A Flex Consumption deploy goes through the app's deployment
   storage container. Confirm on test whether Website Contributor is enough, or whether the
   deploying identity also needs a Storage Blob data role on the app's storage account. If it
   does, add that role assignment to `main.bicep` (as a parameter, the way `keyWriterUserIds` is
   one), not by hand.

## Docs to update when it ships

- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md): the new workflow, and the API's
  place in "From PR to production."
- [runbooks/deploy](../runbooks/deploy.md): the API release steps.
- [partner-api § Operations](../infrastructure/partner-api.md#operations): the
  Deployment bullet, or the reference doc it becomes.
- [search-index-breaking-migration](../runbooks/search-index-breaking-migration.md) stays
  pointed at `deploy.ps1`, since the index role grant is part of the infrastructure job.
- `deploy.ps1`'s header: say that code-only releases go through the workflow, and that
  `-SkipInfrastructure` is the fallback when it isn't available.

## Alternatives

- **An Azure DevOps pipeline** (`azure-pipelines-api.yml` with `AzureFunctionApp@2` and the
  `m4d-release` service connection), the first choice. It would now split deploys across two
  systems, with the web app in GitHub, and needs a service connection; `azure-pipelines.yml` and
  `m4d-release` are due to be deleted.
- **Deploy from VS Code** with the Azure Functions extension. It was rejected in #424: it skips
  the health check and deploys the local working tree.

## Related

- [partner-api](../infrastructure/partner-api.md)
- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md)
- [runbooks/deploy](../runbooks/deploy.md)
