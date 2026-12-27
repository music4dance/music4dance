# music4dance Architecture Docs

The index for everything in `architecture/`. See [CONVENTIONS.md](CONVENTIONS.md) for doc types,
the header block, and the plan lifecycle.

> **Reorganization in progress (2026-10).** Docs have been moved into area folders. The next
> step consolidates finished plans and phase reports into current-state docs and pulls runbooks
> out into `runbooks/`. Until then, the **Kind** column below says what each doc really is, and
> the Runbooks table points at runbook sections still embedded in other docs.

Kind: **Ref** = current-state reference · **Plan** = proposal, not (fully) implemented ·
**Done plan** = completed plan or report, to be folded into a reference doc · **Guide** =
procedural, to become a runbook.

## Start here

| Doc | Kind | What it covers |
| --- | --- | --- |
| [overview](overview.md) | Ref | System map: projects, composition root, request flow (MVC + Vue pages, API), data stores, external services |

## Dances

| Doc | Kind | What it covers |
| --- | --- | --- |
| [dance-domain-model](dances/dance-domain-model.md) | Ref | `DanceLib` types, `dances.json` / `dancegroups.json`, styles, organizations and tempo exceptions, `DanceStats` build/cache/startup, client `DanceDatabase` loading |

## Songs: data model, editing, voting

| Doc | Kind | What it covers |
| --- | --- | --- |
| [song-internal-format](songs/song-internal-format.md) | Ref | The append-only `SongProperty` log: wire format, field reference, edit blocks, user types, index compression |
| [song-details-viewing-editing](songs/song-details-viewing-editing.md) | Ref | Song details page, `SongCore.vue`, editing flow, permissions, pseudo-users, per-dance tempo |
| [song-merge-algorithm](songs/song-merge-algorithm.md) | Ref | Service id matching, duplicate detection levels, title normalization, the history-weaving merge, the post-merge editor and unmerge |
| [song-upload-format](songs/song-upload-format.md) | Ref | `UploadCatalog` file format: header fields, tags, upload form parameters |
| [add-augment-song](songs/add-augment-song.md) | Ref | `/song/augment`: locating a track, server-side lookup/dedup, saving user edits |
| [service-track-lookup](songs/service-track-lookup.md) | Ref | Backend resolution of a Spotify/Apple track ID to a catalog song |
| [shared-id-review](songs/shared-id-review.md) | Ref | Enrichment guard against giving a second song a held Spotify/iTunes/ISRC id, and the `/SharedIds` merge queue (Vue page app) |
| [drop-target-lookup](songs/drop-target-lookup.md) | Ref | `useDropTarget`: pasted service IDs/URLs in ordinary search boxes |
| [dance-family-voting](songs/dance-family-voting.md) | Ref | Voting with style families (International, American, …): auto-selection, family choice modal, vote/tag encoding |
| [unconfirmed-dance-votes](songs/unconfirmed-dance-votes.md) | Ref | Excluding bulk-imported, unconfirmed dance ratings from default search |
| [tempo-validation-rules](songs/tempo-validation-rules.md) | Ref | Half/double-time correction of imported Spotify tempos (`tempo-bot`) |
| [waltz-correction-controls](songs/waltz-correction-controls.md) | Ref | `WaltzCorrectionCard`: fixing Waltz + `4/4` meter conflicts |
| [individual-artists](songs/individual-artists.md) | Ref | `Artists` property, the credit splitter, artist index, backfill and operations |
| [artist-pages](songs/artist-pages.md) | Ref | `/song/artist` page: server wiring, rendering, link generation |
| [tag-system](songs/tag-system.md) | Ref | Tag categories, primary/alias tag rings (`TagGroup`), the `TagManager` cache, index fields, `TagController`, client `Tag`/`TagList`/`TagQuery`, tag editing UI |

## Search

| Doc | Kind | What it covers |
| --- | --- | --- |
| [song-filter](search/song-filter.md) | Ref | `SongFilter` wire format, sub-query classes, Advanced Search, mapping to Azure `SearchOptions` |
| [song-search-service](search/song-search-service.md) | Ref | `SongSearch`: premium gating, user queries, vote/edited-by post-filters, logging |
| [song-search-results](search/song-search-results.md) | Ref | `SongController` list-returning actions and the results pipeline |
| [custom-search-ranking](search/custom-search-ranking.md) | Ref | The Holiday, Halloween and Broadway pages and seasonal Spotify playlists, ranked by how many users tagged each song: `CustomSearch` definitions and the in-memory `RankedSearchService` |
| [saved-searches](search/saved-searches.md) | Ref | Search logging, "My Searches", anonymize/merge |
| [search-index-versioning](search/search-index-versioning.md) | Ref | Index schema versions (`CodeVersion` / `ConfigVersion`, `SongIndexNext`), current index state, launch profiles, known cleanup debt |
| [index-backup-streaming](search/index-backup-streaming.md) | Ref | Unlimited full-index streaming (composite key-set pagination) for backups, clones, migrations and reloads |
| [page-search](search/page-search.md) | Ref | Site-wide free-text search over content pages: the `pages` index on the Free tier `m4d` service, `SearchController`, and the `SelfCrawler` indexer that the weekly Page index workflow runs to build it |

## Music services and playlists

| Doc | Kind | What it covers |
| --- | --- | --- |
| [music-service-integration](music-services/music-service-integration.md) | Ref | Overview: service registry, per-service behavior (incl. Amazon search links + OneLink), purchase IDs/filtering, client rendering |
| [music-service-model](music-services/music-service-model.md) | Ref | `MusicService` class hierarchy, `ServiceTrack`, `AlbumDetails`, property encoding |
| [music-service-api-calls](music-services/music-service-api-calls.md) | Ref | `MusicServiceManager` HTTP flows, Spotify OAuth tokens, enrichment, playlists |
| [playlist-management](music-services/playlist-management.md) | Ref | `PlayList` model, admin UI, SongsFromSpotify / SpotifyFromSearch |
| [spotify-playlist-automation](music-services/spotify-playlist-automation.md) | Ref | What runs when and as whom (app, user and service-account tokens), Logic App jobs, `UpdateBatch`, expiry alerts, known issues |

## Users and admin

| Doc | Kind | What it covers |
| --- | --- | --- |
| [account-management](users-admin/account-management.md) | Ref | Identity, username/password policy, privacy, deletion, user merge |
| [user-name-visibility](users-admin/user-name-visibility.md) | Ref | Who sees real names vs pseudonyms vs `UNAVAILABLE` |
| [admin-pages](users-admin/admin-pages.md) | Ref | Admin navigation (the shared page list, menu, index and breadcrumbs), the Admin area (its controllers, routes and links), the Site & Data, Songs & Tags and Diagnostics pages, and the Vue-rendered admin list pages |
| [bulk-operations](users-admin/bulk-operations.md) | Ref | Bulk song changes: filter-driven `BatchAdminEdit` / `BatchAdminModify` + `SongModifier`, and Admin Search modify/refresh by editor and date range, and the seasonal tag cleanup |
| [offers-and-codes](users-admin/offers-and-codes.md) | Ref | Partner codes and perks for subscribers: the Offer / OfferCode / OfferClaim tables, claiming a code from the account Offers page, the admin upload, batch and claim pages, and carry-over and expiry |
| [payments-and-premium](users-admin/payments-and-premium.md) | Ref | Stripe Checkout purchases and donations, subscription tiers, the `premium`/`trial` roles, expiry, and where premium is gated on server and client |

## Pages and engagement

| Doc | Kind | What it covers |
| --- | --- | --- |
| [frontend-architecture](pages/frontend-architecture.md) | Ref | One Vite entry per page, the `Vue3()` helper and `Vue3.cshtml`, `menuContext` / `model_` / dance and tag database globals, `PageFrame`, shared models and composables, adding a page |
| [tempo-list-page](pages/tempo-list-page.md) | Ref | Dance Tempi page: client-side filtering, shareable URLs |
| [tempo-counter-page](pages/tempo-counter-page.md) | Ref | Tempo Counter page: tap tempo, matching, shareable URLs |
| [content-pages](pages/content-pages.md) | Ref | `/dances/...` dispatcher (style index, dance details, competition categories, wedding), custom searches, New Music, Spotify Explorer |
| [blog-help-sitemap](pages/blog-help-sitemap.md) | Ref | `blogmap.txt` / `helpmap.txt` format, parsing (`SiteMapInfo`), where it's consumed, data history |
| [visitor-engagement-monetization](pages/visitor-engagement-monetization.md) | Ref | Progressive engagement prompts for anonymous visitors and subscribers |

## Security

| Doc | Kind | What it covers |
| --- | --- | --- |
| [bot-and-abuse-defense](security/bot-and-abuse-defense.md) | Ref | Catalog bot short-circuit (`SpiderManager`), identity rate limits + CAPTCHA escalation + lockout, crawler short-circuit on login pages, 4xx-by-URL tracking, `/Admin/Traffic` and `/Admin/Http4xx` |

## Infrastructure and deployment

| Doc | Kind | What it covers |
| --- | --- | --- |
| [hosting-and-identity](infrastructure/hosting-and-identity.md) | Ref | Environments, deployment pipeline and modes, Run From Package, the runtime data root (`M4D_DATA_ROOT`), managed identity per service, App Configuration, startup sequence, health checks, cache-control headers |
| [service-resilience](infrastructure/service-resilience.md) | Ref | Graceful degradation and recovery when SQL, Search, App Configuration, OAuth, email or reCAPTCHA fail; health endpoints; status banner and the persisted admin update message; admin failure emails; known issues |
| [background-work-and-startup](infrastructure/background-work-and-startup.md) | Ref | Hosted services and their start order, `BackgroundTaskQueue`, `DatabaseRecoveryService` hook, `/api/recompute` jobs and their Logic App callers, fire-and-forget admin jobs and `AdminMonitor` |
| [ci-cd-and-release](infrastructure/ci-cd-and-release.md) | Ref | GitHub workflows (CI-SERVER `-warnaserror`, CI-CLIENT lint/type-check/tests, DCO, nightly E2E), `main` ruleset, Dependabot, the Azure DevOps deploy pipeline, PR-to-production flow |
| [configuration-and-feature-flags](infrastructure/configuration-and-feature-flags.md) | Ref | Every configuration key and feature flag: where it's read, its source (appsettings, App Configuration / Key Vault, env vars, user secrets) and default |
| [data-layer](infrastructure/data-layer.md) | Ref | SQL vs search index, `DanceMusicContext` and Identity, the `DanceMusicService` façade, EF migrations (tooling, startup apply), admin backup/restore |
| [partner-api](infrastructure/partner-api.md) | Ref | The partner API (`m4d-api`, Azure Functions over the search index, independent of the web app): the resolve contract and match evidence, API keys and the partner-keys vault, limits and the usage table and page, the unmatched queue, its review page and the partner's read-only lookups page, capacity, operations, and why it isn't in the web app |

## Observability

| Doc | Kind | What it covers |
| --- | --- | --- |
| [usage-tracking](observability/usage-tracking.md) | Ref | Page-view `UsageLog`: server vs client-side recording, batch endpoint, admin analysis pages, the antiforgery 400 root cause |
| [logging-and-diagnostics](observability/logging-and-diagnostics.md) | Ref | Where app logs go (filesystem Warning+), HTTP request logs (storage `m4dlogs`), the app request log with real client IPs (built-in W3C logger, copied hourly to `m4dlogs`), orphaned App Insights, GC snapshots, forced GC, memory dumps |

## Development and testing

| Doc | Kind | What it covers |
| --- | --- | --- |
| [contributor-setup](dev-testing/contributor-setup.md) | Guide | Getting a running server: `m4d.Sandbox` or the real app on an empty DB |
| [contributor-test-environments](dev-testing/contributor-test-environments.md) | Ref | Design of the no-production-access environments: L0 (empty DB) and L1 `m4d.Sandbox` (stubs, seeded users, `SongIndexLocal`) |
| [testing-patterns](dev-testing/testing-patterns.md) | Ref | Server and client test patterns, infrastructure, pitfalls |
| [playwright-e2e-testing](dev-testing/playwright-e2e-testing.md) | Ref | Playwright e2e suite against `m4d.Sandbox` |

## Runbooks

Rows that point outside `runbooks/` are procedures still embedded in other docs. Each will move
into `runbooks/` as its area is consolidated.

| Task | Where it is today |
| --- | --- |
| Roll out a breaking search-index schema change | [runbooks/search-index-breaking-migration](runbooks/search-index-breaking-migration.md) |
| Maintain SpotifyFromSearch playlists (connect the service account, scheduled refreshes, new dances, seasons) | [runbooks/spotify-from-search-maintenance](runbooks/spotify-from-search-maintenance.md) |
| Roll out / re-run / roll back the artist index | [runbooks/artist-index-operations](runbooks/artist-index-operations.md) |
| Roll out the `UserVotes` index field, turn vote searches into OData (`UserVotesFilter`), or roll back | [runbooks/user-votes-index-operations](runbooks/user-votes-index-operations.md) |
| Triage the production 4xx export | [runbooks/triage-4xx](runbooks/triage-4xx.md) (automated by the `analyze-4xx` skill) |
| Respond to an attack or traffic spike on login/register | [runbooks/respond-to-attack](runbooks/respond-to-attack.md) |
| Set up GTM / GA4 engagement tracking | [runbooks/gtm-ga4-setup](runbooks/gtm-ga4-setup.md) |
| Link new blog posts / help articles | [runbooks/link-new-blog-posts](runbooks/link-new-blog-posts.md) |
| Provision a new App Service instance | [runbooks/provision-app-service](runbooks/provision-app-service.md) |
| Deploy to test or production | [runbooks/deploy](runbooks/deploy.md) |
| Set up, verify, purge or turn off the Cloudflare edge cache for anonymous pages | [runbooks/edge-cache](runbooks/edge-cache.md) |
| Add a partner API client, issue, rotate or revoke its keys | [runbooks/add-a-partner](runbooks/add-a-partner.md) |
| Configure service-failure email alerts | [runbooks/configure-failure-email](runbooks/configure-failure-email.md) |
| Renew the AutoMapper license key (yearly; emailed 30 days ahead) | [runbooks/renew-automapper-license](runbooks/renew-automapper-license.md) |
| Refresh the cold-start dance and artist fallback snapshots | [runbooks/refresh-fallback-snapshots](runbooks/refresh-fallback-snapshots.md) |
| Refresh the page search index (run the weekly Page index workflow, or crawl locally) | [runbooks/refresh-page-index](runbooks/refresh-page-index.md) |
| Read production logs (app logs and HTTP request logs) | [runbooks/read-production-logs](runbooks/read-production-logs.md) |
| Set up or check the daily traffic digest on the Mac mini (launchd, service principal, email), or run the morning log triage from a remote session | [runbooks/daily-traffic-digest-mac-mini](runbooks/daily-traffic-digest-mac-mini.md) |
| Upload / download files on the App Service (Kudu; FTP is off) | [runbooks/transfer-files-to-app-service](runbooks/transfer-files-to-app-service.md) |
| Capture memory diagnostics / dumps | [runbooks/capture-memory-diagnostics](runbooks/capture-memory-diagnostics.md) |
| Analyze usage logs | [runbooks/analyze-usage-logs](runbooks/analyze-usage-logs.md) |
| Archive the usage log to blob storage from a point-in-time copy (usage-log plan step 2) | [runbooks/usage-log-archive](runbooks/usage-log-archive.md) |
| Delete archived usage-log rows, rebuild the indexes, build the Date index (usage-log plan step 3) | [runbooks/usage-log-purge](runbooks/usage-log-purge.md) |
| Build the `Searches` query-hash index by hand before its migration's production deploy (#504) | [runbooks/searches-query-hash-index](runbooks/searches-query-hash-index.md) |
| Add a new dance type | [runbooks/add-a-dance](runbooks/add-a-dance.md) |
| Run tempo validation over the existing catalog | [runbooks/validate-catalog-tempo](runbooks/validate-catalog-tempo.md) |
| Import a Dancing with the Stars season (Wikipedia to Upload Catalog) | [runbooks/import-dwts-season](runbooks/import-dwts-season.md) |
| Set up a local contributor environment | [contributor-setup](dev-testing/contributor-setup.md) |

## Open plans

| Plan | Status | Where |
| --- | --- | --- |
| Remove the unused MarkdownDeep pieces (`markdowndeep` npm package, `MarkdownDeepVendor` copy in `m4d.csproj`, `MarkdownDeep.NET.Core`), left over after showdown was replaced with `marked` + `DOMPurify` | Not started; confirm in production logs that nothing requests `/vendor/markdowndeep/` first | [pages/frontend-architecture § Future improvements](pages/frontend-architecture.md#future-improvements) |
| Public API & third-party authorization (DanzQ) | Foundation (PR 1) merged behind a disabled flag; PR 2 on hold after Apple denied the business plan, alternatives being explored | [plans/public-api-authorization](plans/public-api-authorization.md) |
| Delegated identity: move sign-in and credentials to a hosted provider (Entra External ID recommended; Auth0, Logto and an in-house passwordless option compared), keep `ApplicationUser` and roles, Spotify as a connected service, OpenIddict in front for third-party apps | Proposed | [plans/delegated-identity-provider](plans/delegated-identity-provider.md) |
| Partner API: usage over longer periods (range selector and monthly rollup, CSV download, and later options) | Proposed | [plans/partner-api-usage-history](plans/partner-api-usage-history.md) |
| Usage log at scale: windowed admin queries, nightly export to blob (kept indefinitely) pulled by the Mac mini and a one-click local load, 13-month retention with the 5 M server-side-era rows (90% of the database) archived and purged, server-side bot filtering and daily caps, removal of the server-side path | Partially implemented (steps 0 to 6 done, step 7 built) | [plans/usage-log-scaling](plans/usage-log-scaling.md) |
| Offers and codes, later stages: perks like the book link, granting premium with a record of grants, a Stripe webhook, gift subscriptions, music4dance offer codes and Stripe discounts | Partially implemented; stage 1 (partner codes for subscribers) is built, see [offers-and-codes](users-admin/offers-and-codes.md) | [plans/offers-and-codes](plans/offers-and-codes.md) |
| Release pipeline: one manually started run that tests, deploys to test, checks, deploys the same package to production, checks and alerts; recommends moving the deploy to GitHub Actions; later triggered by merge | Partially implemented (phase 1, except the required checks on `main`) | [plans/release-pipeline](plans/release-pipeline.md) |
| Partner API deploy pipeline: routine `m4d-api` code deploys through Azure DevOps; infrastructure stays in `deploy.ps1` | Proposed; deferred while `deploy.ps1` works | [plans/partner-api-deploy-pipeline](plans/partner-api-deploy-pipeline.md) |
| Apple Music API migration: replace the iTunes Search/Lookup API (ISRC backfill, reverse ISRC enrichment, search), plus link switch, customer export and curated playlists | In progress: stage 0 (token + ISRC backfill) built and run over all of INR in production (2026-11-26); 750 songs left with only dead iTunes ids, for stale-id repair (2b) | [plans/apple-music-api-migration](plans/apple-music-api-migration.md) |
| Azure Front Door caching | On hold: superseded by the Cloudflare edge cache; app-side prep shipped | [plans/front-door-caching](plans/front-door-caching.md) |
| Azure tenant and admin identity: work account as admin and billing owner of the existing tenant (now), and two ways to move the subscription into the Microsoft 365 tenant later (scripted in-place move, or a parallel Bicep build with a Cloudflare origin switch) | Proposed; step 1 recommended now, migration deferred | [plans/azure-tenant-and-subscription](plans/azure-tenant-and-subscription.md) |
| Read-only (maintenance) mode: one admin switch that blocks sign-ups, edits and purchases server-side (request filter plus an EF interceptor), drops telemetry writes, and shows the existing banner | Proposed | [plans/read-only-mode](plans/read-only-mode.md) |
| Migrate email off Azure Communication Services (ACS Email retires 2028-09-30) to the existing Microsoft 365 subscription (Graph) or SMTP via a transactional provider | Proposed | [plans/acs-email-migration](plans/acs-email-migration.md) |
| Bot load and public-page rendering (compression, caching, SSR vs. bot HTML vs. Razor shell) | Partially implemented: Phase 1 quick wins (A1–A7) deployed 2026-10-30; Phase 2 (Cloudflare edge cache) built 2026-11-18, in production 2026-11-21; rendering phase not started | [plans/bot-load-and-public-page-rendering](plans/bot-load-and-public-page-rendering.md) |
| Key Vault RBAC migration | Not started (vault `music4dance` still uses access policies, verified 2026-10-01) | [plans/key-vault-rbac-migration](plans/key-vault-rbac-migration.md) |
| Attack mitigation Phase 2+ (WAF, IP reputation, honeypots, user-agent analysis; its alerts moved to site monitoring) | Proposed | [plans/attack-mitigation-phase2](plans/attack-mitigation-phase2.md) |
| Cloudflare migration: DNS from Namecheap to Cloudflare (registration stays), edge proxy, Origin CA certificate, Bot Fight Mode (attack-mitigation step 2.2) | In progress: Phases 1–4 done (DNS on Cloudflare, `www` and `@` proxied, Full (strict)); Phase 6 started (Bot Fight Mode and leaked credentials detection on, 2026-11-07); Phase 5 due by the end of January 2027; Free plan | [plans/cloudflare-migration](plans/cloudflare-migration.md) |
| Cloudflare Pro upgrade: a running list of what we'd turn on (Super Bot Fight Mode, proxying `api`, verified crawlers past the edge cache, more WAF and rate-limiting rules) | Proposed; the zone stays on Free until a trigger in the list is hit | [plans/cloudflare-pro-upgrade](plans/cloudflare-pro-upgrade.md) |
| Contributor environments beyond the sandbox (test deploys, diagnostics, samplified data, own Azure) | Proposed | [plans/contributor-environments-next](plans/contributor-environments-next.md) |
| Log query and alerting (Log Analytics / tuned App Insights); blob storage shipped as the app log upload | Proposed | [plans/log-persistence-options](plans/log-persistence-options.md) |
| Site monitoring and alerting by email: Azure metric alerts and an external uptime monitor, a daily traffic digest on the Mac mini, an in-app detector for traffic waves and sign-in attacks | Partially implemented: Azure metric alerts created 2026-11-20; uptime monitor, digest and detector not started | [plans/site-monitoring-and-alerting](plans/site-monitoring-and-alerting.md) |
| Memory diagnostics: history, allocation tracking, pressure health check | Proposed | [plans/memory-diagnostics-next](plans/memory-diagnostics-next.md) |
| Visitor engagement next steps (post-launch priorities, enhancements) | Proposed | [plans/visitor-engagement-next](plans/visitor-engagement-next.md) |
| Add-song matching: compare artists, titles and lengths the way the shared-id review does | Proposed | [plans/add-song-matching-next](plans/add-song-matching-next.md) |
| Genre tag quality: Spotify artist-level genres spread over every song (holiday bleed), seasonal playlist tags imported year round, Apple compilation genres; options from season windows to Apple as the primary source | Partially implemented: Spotify mixes soft deleted, Spotify genre fetching removed, seasonal tag cleanup batch built (2026-11-29); Apple-side fixes and the broader Spotify-genre decision open | [plans/genre-tag-quality](plans/genre-tag-quality.md) |
| Artist alias fix-up: optionally rewrite credits to the name `ArtistAliases` gives (folding into individual artists, artist pages and song-page links shipped 2026-11-22) | Proposed (optional) | [plans/artist-alias-fixup](plans/artist-alias-fixup.md) |
| Shared-id ownership: give each shared id to the song it belongs to | Partially implemented: Sort out ids (per card and per page) shipped 2026-11; bulk task, bad-id report and telling a missing track from a failed lookup next | [plans/shared-id-ownership](plans/shared-id-ownership.md) |
| Dance family voting next steps | Proposed | [plans/dance-family-voting-next](plans/dance-family-voting-next.md) |
| Admin section reorganization: `showDiagnostics` and `dbAdmin` merged into one `siteAdmin` role, six sections driven by one shared nav list (expandable menu, nested index), Diagnostics split into pages, Initialization and Cleanup and Uploads and Backups split up, legacy tasks, merge candidates and tail/delta backups removed, state-changing GETs made POSTs | Partially implemented: phases 1 to 7 (including the Admin area controller split) shipped 2026-12; deleting the retired roles next | [plans/admin-section-reorganization](plans/admin-section-reorganization.md) |
| Update message beyond one App Service plan (App Config / Blob) | Partially implemented: persisted, shared file within a plan shipped 2026-10-25 | [plans/persistent-update-message](plans/persistent-update-message.md) |

## Coverage gaps

Areas with real code but no architecture doc yet. None are known right now: every area
previously listed here has a reference doc in the index above.

When you notice another gap, add it here.
