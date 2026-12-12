# Azure Tenant, Admin Identity and Subscription Migration

**Type:** Plan
**Status:** Proposed. Step 1 (work account as admin, no migration) recommended now; the
migration options are for later, if at all
**Last verified:** 2026-12-12 (read-only `az` and Microsoft Graph queries)
**Related:** [delegated-identity-provider](delegated-identity-provider.md),
[acs-email-migration](acs-email-migration.md), [read-only-mode](read-only-mode.md),
[key-vault-rbac-migration](key-vault-rbac-migration.md),
[hosting-and-identity](../infrastructure/hosting-and-identity.md)

Tenant ids, subscription ids, account names and the step-by-step for step 1 are in
`local/azure-tenant-cleanup.md` (gitignored). This doc keeps to what's safe to commit.

## Where things stand

- The Azure subscription lives in a **workforce tenant created in 2014**, when `music4dance.net`
  mail was a Hotmail/Outlook.com custom domain. That tenant has no verified custom domain (only
  its `onmicrosoft.com` name), no Microsoft 365 licenses, and no member users: its only users
  are two **personal Microsoft accounts** (MSAs), added as guests. One of them created the
  tenant in 2014; the other (the owner's everyday personal account) holds Global Administrator,
  subscription Owner and the data-plane roles.
- `music4dance.net` and the business mailbox (the **work account**) live in a **separate
  Microsoft 365 Business tenant**, created later when mail moved to Microsoft 365.
- The subscription is pay-as-you-go. It's still named "Visual Studio Enterprise" from an expired
  small-business benefit.

## 1. What's wrong with running Azure from a personal account

| Issue | Why it matters here |
| --- | --- |
| **Ownership.** Business assets (the site, its database of user accounts, the payment-processing setup, the bill) are owned by a personal identity | Hard to separate business from personal for accounting, for a future collaborator, or for handing the site on. Consumer accounts can't be transferred to someone else |
| **Account recovery and lockout.** Consumer accounts are recovered through consumer support flows. Microsoft also closes personal accounts that go unused for two years | The 2014 account is probably the **billing account admin** and is rarely signed into. If it were closed for inactivity, recovering billing control would be a support case. If the everyday personal account were locked (suspicious activity, lost phone), there's no second admin path |
| **Security controls you can't set.** For a guest MSA, the Azure tenant can't require MFA strength, apply Conditional Access, or see the account's own security posture. Microsoft 365 gives the work account security defaults or Conditional Access, sign-in risk and admin-managed MFA | The tenant that holds production, and soon the identity tenant for every site user, is guarded by a consumer account's settings |
| **Blast radius.** The everyday personal mailbox is the one used for shopping, newsletters and everything else | A phished personal account is a compromised production subscription |
| **Ambiguous sign-in.** The 2014 MSA's sign-in name was a `@music4dance.net` address, the same domain as the work account | The "Work or school account, or personal account?" picker, and confusion about which identity owns what |
| **Tooling friction.** Guests in a tenant with no custom domain have `#EXT#` user names, need `--tenant` on every `az login`, and show up oddly in role assignments and audit logs | Small but constant |

## 2. How adding the work account mitigates it (step 1)

Invite the work account into the Azure tenant as a guest, make it Global Administrator and
subscription Owner, mirror the data-plane roles, and transfer **billing ownership** to it with
"Move subscription tenant" cleared. Details in the local doc.

| Issue | After step 1 |
| --- | --- |
| Ownership | Billing and day-to-day administration sit with the business identity. **Mitigated** |
| Recovery and lockout | Two independent admins: the work account for daily use, the personal account kept as break-glass. The rarely used 2014 account is removed once billing has moved. **Mitigated** |
| Security controls | The work account's own tenant enforces MFA; the Azure tenant can trust that MFA through cross-tenant access settings. Conditional Access still needs Entra ID P1 (included in Microsoft 365 Business Premium). **Mostly mitigated** |
| Blast radius | Production access no longer rides on the everyday personal mailbox, once the personal account's Owner role is reduced to break-glass. **Mitigated** |
| Ambiguous sign-in | Fixed when the 2014 account's alias is changed or the account closed. **Mitigated** |
| Tooling friction | The work account is still a guest in a tenant with no custom domain. **Not mitigated**: that needs a migration (below) |

Step 1 changes no resources, has no downtime, and every step is reversible. Do it before
creating the Entra External ID tenant, so the work account creates and administers that tenant.

## 3. Other things that have accumulated

A decade of ad hoc changes, from the current resource list. None is urgent; most are cheap to fix
in place and don't need a migration. A migration would fix all of them at once.

| Area | What's there | Suggested fix |
| --- | --- | --- |
| **No infrastructure as code for the main site** | Only the partner API (`m4d-api/infra`) is Bicep. The web app, plan, SQL, Search, App Configuration, Key Vault, storage, Logic Apps and alerts were made by hand in the portal | Write Bicep for them. This is the main prerequisite for the parallel build below, and useful on its own for disaster recovery |
| **Test and production share everything but the App Service** | One subscription, one App Configuration store, one Key Vault, one Search service, one SQL server | Acceptable at this size, but it means there's no safe rehearsal environment for infrastructure changes. A migration could split them |
| **Leftover resource groups and resources** | `Default-Web-WestUS` (a portal dashboard, two "Migration" action groups, a Failure Anomalies rule for an App Insights resource that's gone), `DefaultResourceGroup-WUS` and `LogAnalyticsDefaultResources` (auto-created Log Analytics workspace and query pack), the orphaned `m4d-staging` App Insights and its Failure Anomalies rule, `m4d-logs` workspace | Check each for cost and use; delete what's unused |
| **Resource group naming** | `m4d-Web` and `m4d-web` (same group, mixed case in different resources' ids), `m4d-sql` separate from `m4d-Web`, `m4d-api` / `m4d-api-test` | Cosmetic. Leave unless migrating |
| **Old certificates** | Two thumbprint-named App Service certificates in the old webspace, besides the two current ones | Check expiry; delete the old ones if nothing binds them |
| **Key Vault `music4dance` uses access policies** | The partner-API vaults use RBAC | [key-vault-rbac-migration](key-vault-rbac-migration.md) |
| **Service principals with secrets** | `mySP` (2020, subscription Contributor, secret), two Azure DevOps service connections (secrets), the dev service principal (secret) | Delete `mySP` if unused. Move the DevOps connections to workload identity federation (no secret). Track secret expiry dates |
| **Mixed identity types** | The web apps use system-assigned managed identities; the page indexer uses a user-assigned one | Fine as is. The cross-tenant email option needs a user-assigned identity on the web app |
| **Region** | Everything is in West US, the oldest US West region | No action; just note that some newer features ship to West US 2/3 first |
| **Email** | ACS email (retiring 2028) with DKIM records for both ACS and Microsoft 365 in DNS | [acs-email-migration](acs-email-migration.md) |
| **Accounts outside Azure** | The Azure DevOps organization, GitHub, Cloudflare, Namecheap (registrar), Stripe, Google and Facebook sign-in apps, Spotify and Apple developer accounts. Which identity owns each is not recorded anywhere | List them with their owning login, recovery method and second admin (in the local doc, not here). Move business ones to the work account where the service allows |

## 4. Migrating the subscription to the Microsoft 365 tenant

The only thing step 1 doesn't fix is that Azure lives in a separate, domain-less tenant. Moving
it into the Microsoft 365 tenant would mean one directory, no guests, and the work account as a
native member. Two ways to do it.

### Option B: move the subscription in place, scripted

Azure's "Change directory" moves the subscription and its resources to another tenant. The
resources and their data stay where they are; **every identity binding breaks**:

- All Azure role assignments are deleted (about 75 here, 68 of them managed-identity grants).
- System-assigned managed identities must be disabled and re-enabled (new principal ids).
  User-assigned identities (`m4d-page-indexer`) must be deleted, re-created and re-attached, and
  their federated credentials (the GitHub workflow) re-added.
- Key Vault: the vault's tenant id must be updated and its access policies re-created; it's
  inaccessible until then.
- SQL server: the Entra admin is reset; database users created from Entra identities have to be
  re-created.
- App registrations don't move: the dev service principal, the DevOps service connections and
  the traffic digest's app are re-created in the new tenant, with configuration updated.

**Can it be scripted with a revert script?** Mostly, yes, but with an outage that scripting
doesn't remove:

- The directory change itself is a portal operation, done by someone who is Owner on the
  subscription and a user in both tenants (the work account, after step 1).
- Everything around it can be scripted, and **the key design point is that the restore script
  is declarative, not a replay**: it says "the web app's identity gets App Configuration Data
  Reader on the store, Key Vault Secrets User on the vault, Search Index Data Reader on the
  service, …", looks up the *current* principal ids, and grants. Run in either tenant, it
  produces the same result. That makes it its own revert script: to roll back, change directory
  back and run the same script again.
- Scripts:
  1. `export-inventory.ps1`: every role assignment, identity, Key Vault access policy, SQL
     Entra admin and Entra-based database user, app registration with its redirect URIs and
     credentials (names only), app settings that reference principal or client ids, and the
     federated credentials. Output to `local/` (it holds ids). Run before and diff after.
  2. `desired-access.ps1` (or Bicep role-assignment modules): the declarative grants, idempotent.
     Writing it is most of the work, and it's worth having anyway: today nothing documents
     why each of the 68 grants exists.
  3. `post-move.ps1`: re-enable system identities, re-create the user-assigned identity and its
     federated credential, update the Key Vault tenant id, set the SQL Entra admin, run
     `desired-access.ps1`, re-create database users, restart the apps, run health checks.
  4. Test it first on a **throwaway subscription** with a small copy of the setup (one App
     Service, one Key Vault, one storage account, one SQL database), moved between two tenants
     and back. Test and production share the real subscription, so there's no other rehearsal.

- **Downtime:** from the directory change until `post-move.ps1` has finished and the apps have
  restarted. Production can't read Key Vault, App Configuration, Search or SQL in that window.
  Scripted, perhaps 20–40 minutes; the first run of anything is slower. [Read-only
  mode](read-only-mode.md) doesn't help much here, because the app loses its data stores, not
  just its writes. An App Service maintenance page (`app_offline.htm`) is the honest option.
- **Revert:** change directory back and run `post-move.ps1` again. That's a second outage of
  the same length, not an instant undo.

**Effort:** 3–5 days, mostly writing and testing `desired-access.ps1` and the throwaway
rehearsal. **Risk:** medium once rehearsed; the outage is certain.

### Option C: build in parallel, copy the data, switch the origin

Create a new subscription in the Microsoft 365 tenant, owned and billed by the work account.
Build the whole system there from Bicep, get it working on its own `azurewebsites.net` names,
then copy the data and point Cloudflare at it. The old subscription keeps running untouched
until the new one has proven itself.

**Why this suits music4dance:** DNS is on Cloudflare with `@` and `www` **proxied**. Changing a
proxied record's target takes effect at Cloudflare's edge within seconds, with no DNS TTL wait
for visitors. So the switch, and the switch back, are each one record change.

**Build (no effect on production):**

1. Bicep for everything in the main site (see [section 3](#3-other-things-that-have-accumulated)):
   App Service plan and web apps, SQL server and databases, the two Search services, App
   Configuration, Key Vault (RBAC this time, which retires the
   [Key Vault RBAC plan](key-vault-rbac-migration.md)), storage for logs, the Logic Apps,
   action groups and metric alerts, and the partner API's existing Bicep pointed at the new
   subscription. Managed identities and role grants are part of the Bicep, so the grants are
   documented by construction.
2. **Names change** where Azure names are global: the web app (`msc4dnc.azurewebsites.net`), the
   search service, App Configuration store, Key Vault and SQL server all need new names.
   Configuration that names them (App Configuration endpoint, `SEARCHINDEX` service URL,
   connection strings, the Logic Apps' target URLs, the `analyze-logs` and `analyze-traffic`
   skills, runbooks) gets a pass. Collecting these into App Configuration first makes the
   switch a config change.
3. New app registrations in the Microsoft 365 tenant: the dev service principal, the Azure
   DevOps service connection (as workload identity federation, no secret), the traffic digest,
   the GitHub federated credential for the page indexer.
4. External services keyed to the domain need no change, because `music4dance.net` stays the
   same: Google, Facebook and Spotify OAuth redirect URIs, Stripe's return URLs, the partner
   API's `api.` hostname.
5. **Custom domain on the new web app:** add a second `asuid` TXT value for the new
   subscription's domain verification id (TXT records can hold several values), add the
   hostnames, and bind the certificate the old app uses for Cloudflare's Full (strict) mode.
6. **Data protection keys:** copy the key ring from the old app's `/home` to the new one, so
   sign-in cookies and antiforgery tokens survive the switch. If that doesn't work in
   rehearsal, everyone is signed out once at cut-over; acceptable but worth a line in the
   banner.
7. **Smoke-test the new site** on its `azurewebsites.net` name against a copy of production
   data: sign in, search, song details, an edit, a purchase in Stripe test mode, the admin
   pages, health endpoints, the Logic Apps (pointed at the new site, disabled until cut-over).

**Copy the data (rehearse once, then for real):**

| Store | How |
| --- | --- |
| SQL (`music4dance_db`) | Database copy doesn't work across tenants. Export a BACPAC to storage and import it into the new server, or use the app's own admin backup and `ReloadDatabase`. Rehearsal measures how long it takes; that sets the read-only window |
| Search indexes (`SongIndexProd`, `pages`) | The index backup and load (see [index-backup-streaming](../search/index-backup-streaming.md)), or rebuild `pages` with the Page index workflow |
| Key Vault secrets | Script: list the old vault's secrets, set them in the new vault. Rotate the ones that should rotate anyway |
| App Configuration | `az appconfig kv export` / `import`, then fix the values that name old resources |
| `/home/data/m4d/AppData` (update message, dance stats cache, artist index snapshot, admin backups) | Kudu zip download and upload (see [transfer-files-to-app-service](../runbooks/transfer-files-to-app-service.md)); the caches can also just be rebuilt |
| Partner API storage (keys, usage tables) | `azcopy` table/blob copy, or re-deploy and re-issue the one partner's key |
| Log storage (`m4dlogs`) | Don't copy; keep the old account read-only until its retention runs out, or copy only what triage needs |

**Cut-over (the only user-visible part):**

1. Announce in the banner a day ahead.
2. Turn on [read-only mode](read-only-mode.md) on the old site. Browsing continues; edits and
   sign-ups pause.
3. Final copy of SQL (and the AppData files that changed). The index is rebuilt or reloaded on
   the new side.
4. Turn on read-only mode on the new site too, and check it against the copied data.
5. In Cloudflare, change the `@` and `www` targets to the new web app. Purge the edge cache.
   Traffic moves within seconds.
6. Watch for an hour: health, logs, a test edit by an admin (which needs read-only off), then
   turn read-only off on the new site.
7. Enable the new Logic Apps; disable the old ones.
8. Leave the old subscription running, read-only, for a week or two. Then stop it, keep a
   final backup, and delete it.

**Revert:**

- Before step 6 turns writes back on: point Cloudflare back at the old site and turn its
  read-only mode off. **Nothing is lost**, because nothing was written anywhere.
- After writes resume on the new site: pointing back loses whatever was written since, unless
  the new database is copied back first (the same procedure in reverse, under read-only mode
  again). So decide go/no-go during step 6's hour, while still read-only.

**Downtime:** none for browsing. Edits and sign-ups pause for the final copy plus checks,
probably 30–90 minutes, measured in the rehearsal.

**Cost:** double the hosting bill for the overlap (a few weeks), plus a one-time few dollars of
storage for BACPACs. Writing the Bicep is the main cost: about 1–2 weeks of focused work for the
whole thing.

### Comparison

| | Step 1 only | B: move in place | C: parallel build |
| --- | --- | --- | --- |
| Fixes the personal-account issues | Yes | Yes | Yes |
| Removes the guest / separate-tenant setup | No | Yes | Yes |
| Fixes the accumulated issues (IaC, leftovers, RBAC vault, test/prod split) | No | No | Yes, by construction |
| Outage | None | 20–40 min, fully down | None for browsing; 30–90 min of read-only |
| Revert | Undo any step | A second move and the same outage | One Cloudflare change, lossless until writes resume |
| Rehearsal | Not needed | Throwaway subscription between two tenants | The new environment *is* the rehearsal |
| Effort | About an hour | 3–5 days | 1–2 weeks, most of it Bicep with lasting value |
| Extra cost | None | None | A few weeks of double hosting |

## Recommendation

1. **Do step 1 now.** It fixes everything about ownership and account risk, without downtime,
   and it should come before the External ID tenant is created.
2. **Build [read-only mode](read-only-mode.md)** regardless. It's useful for ordinary
   maintenance and it's what makes option C lossless.
3. **Don't do option B.** Its only advantage over C is less up-front work, and it buys that with
   a certain full outage and a revert that's another outage.
4. **Do option C if and when** the infrastructure-as-code is wanted for its own sake, or another
   project needs a rebuild anyway (a region change, a test/production split, the Key Vault RBAC
   migration). Bundle them. The guest-account friction alone isn't worth 1–2 weeks.

## Open questions

- Who is the billing account admin today? (Decides who starts the billing transfer in step 1.)
- Which Microsoft 365 plan? Business Premium includes Entra ID P1 (Conditional Access), which
  strengthens step 1 and makes option C's single-tenant result more valuable.
- Does the Entra External ID tenant's billing link survive a subscription directory change
  (option B)? Not documented; option C sidesteps it by linking the external tenant to the new
  subscription from the start.

## Sources

- [Transfer an Azure subscription to a different Microsoft Entra directory](https://learn.microsoft.com/en-us/azure/role-based-access-control/transfer-subscription)
- [Associate or add an Azure subscription to your tenant](https://learn.microsoft.com/en-us/entra/fundamentals/how-subscriptions-associated-directory)
- [Managed identities FAQ (moving a subscription)](https://learn.microsoft.com/en-us/entra/identity/managed-identities-azure-resources/managed-identities-faq)
