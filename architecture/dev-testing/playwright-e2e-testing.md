# Playwright End-to-End Testing

**Type:** Reference
**Status:** Current. Implemented; `e2e/tests/` has 22 spec files, about 75 tests, as of 2026-12-29.
**Last verified:** 2026-12-29 (coverage tables checked against the specs)
**Code:** `e2e/`, `.github/workflows/e2e.yaml`

**Context:** [contributor-test-environments.md](contributor-test-environments.md) built
`m4d.Sandbox` — a second ASP.NET Core host that boots the real controllers/views/middleware
against in-memory stand-ins for SQL Server and Azure Search, with no external services and
nothing to install. That document flagged browser-driven e2e as newly possible but out of
scope for that PR (L1e: _"Browser-driven e2e becomes possible at all... the first point in the
whole document where Playwright-style testing of voting, tag editing, or playlist creation is
available cheaply"_) and left it as an open question (_"Is the CI end-to-end smoke test against
`m4d.Sandbox` still worth adding?"_). This document is that plan: how to set up Playwright
against `m4d.Sandbox` locally and in the cloud, and what minimal set of tests gives reasonable
coverage of the core site.

This closes that open question. It does not revisit anything already settled in
contributor-test-environments.md — `m4d.Sandbox`, the seeded users, and `SongIndexLocal`'s
search/filter/sort (L1f) are treated as given.

---

## Why this is cheap now, and wasn't before

Every earlier point in this document's prerequisite chain would have made e2e testing either
impossible or expensive:

- Against production or the shared `m4d-test` deploy: real user data, a deploy cycle per
  iteration, and no reset between runs.
- Against `m4d` run locally with a real LocalDB + Azure Search: needs a database engine
  installed, real search credentials, and third-party keys for anything touching login.
- Against `m4d.Sandbox` before L1f: the song-list/browse UI always came back empty, so nothing
  reachable through search could be exercised — only direct links to seeded songs worked.

Against `m4d.Sandbox` today: `dotnet run`, no installed database, no keys, ~400 real (already
public) seeded songs reachable through the actual search/filter UI, and three seeded users
covering the three privilege tiers that matter (admin / editor / plain). State is in-memory, so
a clean slate is a process restart, not a database reset script.

---

## Environment Setup

### What Playwright drives

`m4d.Sandbox` serves the same Razor views and the same compiled Vue islands as production —
project reference, not a reimplementation (see contributor-test-environments.md L1b). The one
gap: `wwwroot/vclient` (the Vite build output) is gitignored and doesn't exist on a fresh
checkout. `m4d.Sandbox` now creates that directory on startup so the server returns 200 instead
of 500 (see the "Create wwwroot/vclient on startup" fix), but an **empty** `vclient` means no
Vue islands actually mount — voting, tag editing, and search all live in Vue components, so a
client build is not optional for this test suite the way it is for a bare API smoke check.

**Local and CI both need `yarn build` to have run at least once** before `m4d.Sandbox` starts,
so the manifest points at real bundles. There's no need to rebuild on every test run — only
when client source changes.

### Where the Playwright project lives

A new top-level `e2e/` directory, sibling to `m4d/`, `m4dModels/`, `m4d.Sandbox/` — not nested
inside `m4d/ClientApp/`. Reasoning:

- These tests drive the whole stack (server-rendered Razor + Vue islands + in-memory EF +
  `SongIndexLocal`), not client-only units. `m4d/ClientApp`'s Vitest suite is a different
  concern (component-level, no server) and stays untouched.
- `e2e/` gets its own `package.json`/lockfile via Yarn (matching the project's yarn-not-npm
  convention), independent of `ClientApp`'s dependency set. Playwright has no reason to share a
  `node_modules` tree with Vue/Vite tooling.
- This mirrors the precedent `SelfCrawler` already sets: a project that lives in the solution
  and is real, but is deliberately outside the default build/test loop (`Test All` excludes it;
  CI excludes it) because it's a different kind of test with different infrastructure needs.
  `e2e/` is the same shape, one layer up the stack.

Proposed layout:

```
e2e/
  package.json
  playwright.config.ts
  tsconfig.json
  fixtures/
    test.ts             # the suite's own `test`: fails on script errors (see below)
    auth.ts             # login(page, tier) helper — admin / editor / tester
    songs.ts            # findSeededSong(page, danceId), saveSongChanges(page)
    search.ts           # results-list readers, submitAdvancedSearch(page, sort)
    artists.ts          # artist index and credit helpers
  tests/                # one file per area; see Coverage Plan
  .gitignore            # test-results/, playwright-report/, blob-report/
```

Kept deliberately flat — a handful of small fixture helpers, not a full page-object framework.
Per CLAUDE.md, no abstraction beyond what the spec files actually need.

### Local setup

Prerequisites beyond what contributor-setup.md already documents: Node 22 (already required for
`ClientApp`) plus the Playwright browser binaries, installed once via `yarn playwright install
chromium` (Chromium only for v1 — see [Browser matrix](#browser-matrix-start-narrow)). Use `yarn`,
not `npx`, to run Playwright's own CLI — `e2e/.yarnrc.yml` sets `nodeLinker: pnpm`, and `npx`
can't resolve the local `playwright` binary under that linker (`sh: 1: playwright: not found`).

```bash
# one-time, or after client source changes
cd m4d/ClientApp && yarn build

# one-time
cd e2e && yarn install && yarn playwright install chromium

# run the suite — playwright.config.ts's webServer block starts m4d.Sandbox for you
cd e2e && yarn test
```

`playwright.config.ts`'s `webServer` option launches `dotnet run --project ../m4d.Sandbox`
itself (Playwright's built-in support for "start a server, wait for it to respond, then run
tests, then tear it down") — so a contributor doesn't need two terminals. The sandbox answers
every request with a 503 until its songs are seeded, which Playwright doesn't count as ready, so
no test starts on an empty song library.

That command passes **`-p:BaseOutputPath=local/build-out/`**, the same escape hatch CLAUDE.md
documents for `Server: Build (Unlocked)`. `m4d.Sandbox` references `m4d`, so without it the
rebuild collides with a running dev server's locked `bin/*.dll` and the whole run dies before a
single test starts (`MSB3027: ... The file is locked by: "m4d"`). It costs nothing when no dev
server is up. `M4D_SANDBOX_URL` still skips the `webServer` block entirely and points the suite
at a sandbox started some other way. Point `baseURL` at the
**HTTP** URL (`http://localhost:65085`), not HTTPS: `m4d.Sandbox/appsettings.json` already sets
`DISABLE_HTTPS_REDIRECT: true` for exactly this kind of no-friction scenario, and using HTTP
sidesteps the dev-cert-trust step entirely, locally and in CI alike. If a test specifically needs
to exercise HTTPS-only behavior later, that's a deliberate opt-in on that one test, not the
suite default.

Sample `playwright.config.ts` shape:

```ts
import { defineConfig } from "@playwright/test";

export default defineConfig({
  testDir: "./tests",
  fullyParallel: false, // shared in-memory server state — see Concurrency below
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? "html" : "list",
  use: {
    baseURL: "http://localhost:65085",
    trace: "retain-on-failure",
    video: "retain-on-failure",
  },
  webServer: {
    command: "dotnet run --project ../m4d.Sandbox --no-launch-profile",
    url: "http://localhost:65085",
    reuseExistingServer: !process.env.CI,
    timeout: 60_000,
  },
  projects: [{ name: "chromium", use: { browserName: "chromium" } }],
});
```

`--no-launch-profile` avoids `launchSettings.json`'s `launchBrowser: true` popping a browser
window during automated runs; the fixed port comes from that same file
(`applicationUrl`) and needn't be repeated in config beyond the `url`/`baseURL` Playwright needs.

### Concurrency: serial by design, for now

`m4d.Sandbox`'s state — the EF InMemory database and `SongIndexLocal`'s song dictionary — is
**one shared mutable process**, not a fresh instance per test the way unit tests get a fresh
`DanceMusicTester` context each. Two tests voting on the same song, or racing to create playlists
with the same name, would be flaky by construction, not by accident. `workers: 1` /
`fullyParallel: false` sidesteps that entirely for v1: correctness over speed, and the whole
suite is small enough (single-digit spec files) that serial execution is still fast.

Each test that mutates state should also leave it clean where possible — voting tests use the
existing **"Undo My Changes"** affordance ([SongCore.vue:492](../../m4d/ClientApp/src/pages/song/components/SongCore.vue#L492))
rather than relying on process restart between tests, and tests that create new entities
(playlists) give them test-run-unique names (e.g., a timestamp or random suffix) so reruns don't
collide with leftovers from a previous failed run.

If this becomes a bottleneck later, the next lever is `m4d.Sandbox`'s already-flagged, not-yet-
built `/sandbox/reset` endpoint (contributor-test-environments.md, L1e open question) — reset
between test files instead of relying on tests to self-clean. Not needed to start.

### Every test also checks for script errors

Import `test` and `expect` from `fixtures/test.ts`, not from `@playwright/test`. That `test` fails
when a page it opened threw a `TypeError` or similar in one of the site's own bundles, even if
everything the test looked at was fine. Vue logs an error thrown while rendering and carries on
without that component, so a missing button or a half-empty row otherwise goes unnoticed. It
ignores failed requests (the sandbox answers 503 for the services it can't stand in for) and
scripts that aren't ours, so it also works against a deployed site.

### Waiting for a save

On a song page, save with `saveSongChanges(page)` before a reload. It waits for the Save button to
go away, which happens only once the server has answered. Waiting for "Undo My Changes" isn't
enough after an earlier save, because it's already showing, and a reload that beats the request
loses the edit. That race failed a nightly run of `song-artists.spec.ts`.

### Selector strategy

The codebase has almost no `data-testid`/`data-test` attributes today (a couple in
`CheckedList.vue`, nothing elsewhere) — but it doesn't need them. Buttons and form fields already
carry visible, stable text (`"Edit"`, `"Undo My Changes"`, `"Add Dance Style"`,
`asp-for="Input.UserName"` with a real label) because `bootstrap-vue-next` components and Razor
`asp-for` both produce accessible markup by default. **Prefer Playwright's role/label locators**
(`getByRole("button", { name: "Undo My Changes" })`, `getByLabel("Username")`) over CSS selectors
or added test IDs — they're more resistant to markup churn and they double as a light
accessibility check for free. Reach for `data-testid` only where a control is genuinely
unlabeled (an icon-only `unplugin-icons` button with no `aria-label`) — and add the missing
`aria-label` instead, where that's the real gap, rather than papering over it with a test hook.

### Browser matrix: start narrow

Chromium only for v1. This is deliberately not a cross-browser compatibility suite — it's
functional coverage of core flows. Add Firefox/WebKit projects later only if a browser-specific
bug actually shows up; running three engines from the start triples CI time for a hypothesis
with no evidence behind it yet.

### Cloud / CI setup

Per your instinct: **a separate workflow, not folded into `ci-server.yaml`/`ci-client.yaml`.**
Those two are fast, deterministic, and gate every PR; a browser-driven suite is inherently
heavier (browser install, two build steps, a running server) and — until it's proven stable —
shouldn't be able to block a merge on its own flakiness. Proposed `.github/workflows/e2e.yaml`:

```yaml
name: E2E

on:
  workflow_dispatch:
  schedule:
    - cron: "0 10 * * *" # nightly
  # Promote to `pull_request` once the suite has proven stable for a couple of weeks.

jobs:
  playwright:
    runs-on: ubuntu-latest # confirmed - see the OS note below
    steps:
      - uses: actions/checkout@v7

      - uses: actions/setup-node@v7
        with:
          node-version: "22.x"
      - run: corepack enable

      - name: Build client
        working-directory: m4d/ClientApp
        run: |
          yarn install --network-timeout=300000
          yarn build

      - uses: actions/setup-dotnet@v6
        with:
          dotnet-version: "10.x"
      # Debug, not Release: playwright.config.ts's webServer runs `dotnet run` with no
      # --configuration flag, which defaults to Debug. Building Release here would warm up an
      # output dotnet run never looks at, leaving the real Debug build to happen live inside
      # webServer.timeout.
      - run: dotnet build m4d.Sandbox/m4d.Sandbox.csproj --configuration Debug

      - name: Install Playwright
        working-directory: e2e
        run: |
          yarn install --network-timeout=300000
          yarn playwright install --with-deps chromium

      - name: Run Playwright
        working-directory: e2e
        run: yarn test
        env:
          CI: true

      - uses: actions/upload-artifact@v7
        if: (!cancelled())
        with:
          name: playwright-report
          path: e2e/playwright-report/
          retention-days: 14
```

**OS choice — confirmed via a live run.** `ci-server.yaml` runs on `windows-latest`; nothing found
in this investigation explains why (no `LocalDB` connection string is referenced outside
`m4d/appsettings.json`'s default, and `m4d.Sandbox` uses `UseInMemoryDatabase` exclusively — no
local database engine at all). `ubuntu-latest` is cheaper and faster for GitHub-hosted runners,
and a real `workflow_dispatch` run confirmed `m4d.Sandbox` boots and serves correctly there
(https://github.com/music4dance/music4dance/actions/runs/34004859307) — no Windows-only
dependency inherited through `m4d.csproj`. That run also caught a real, pre-existing bug that only
a case-sensitive filesystem could surface: `DMController.ReadJsonFile` requested
`danceGroups.json` (capital G) while the file on disk is `dancegroups.json`, silently masked on
Windows/WSL's case-insensitive filesystems (fixed in #266).

**Why nightly + on-demand, not on every PR:** matches the "separate GitHub Action outside CI"
instinct — this suite costs real minutes (client build + browser install + server boot) on every
run, and a new suite is more likely to be flaky in its first weeks than `ci-server`/`ci-client`
already are. Nightly gives fast feedback on regressions without being a merge gate from day one;
`workflow_dispatch` lets it be run on demand against a specific PR/branch while stabilizing.
Revisit `pull_request` triggering once it's been green for a couple of weeks.

The workflow as shipped has grown since this proposal: a `check-activity` gate that skips the
nightly run when the commit already passed, a check that some tests actually ran, and a `verify`
job that fails the run if Playwright was skipped when it shouldn't have been. See the E2E section
of [ci-cd-and-release](../infrastructure/ci-cd-and-release.md#e2e) for how they fit together.

---

## Coverage Plan

The goal is **reasonable coverage of core functionality with a minimal number of tests** — not
exhaustive coverage of every page listed under `m4d/ClientApp/src/pages/`. Pick one thin,
representative slice through the stack per concern, and let unit/integration tests (which are
much cheaper to write and run) continue to carry the depth.

### Tier 1 — built

| Spec                        | Exercises                                                                                                                   | Why it earns a slot                                                                                                                                                             |
| ---------------------------- | ----------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `smoke.spec.ts`               | Home page loads; `PageFrame` chrome (nav, footer) present; dance index loads           | Cheapest possible regression guard for "the app boots and serves real HTML/JS" — exactly the class of bug the `wwwroot/vclient` 500 and the missing `Vite:Server` config were    |
| `auth.spec.ts`                | Login as each of the three seeded tiers (admin/editor/tester); the Admin menu shows for the admin only. Also that signing in from a search brings all of it back | Proves the seeded-user story (L1d) actually gates the UI the way the design intends, not just that the accounts exist                                                          |
| `search-and-browse.spec.ts`   | Filter by dance and tag, and by tempo range through the form; sort by tempo from the column header, both ways; page through every result; the empty result; header search suggestions and the search page | Directly regression-tests L1f (`SongIndexLocal.Search`) through its real caller (`SongSearch.Search()`), the one path this whole environment previously couldn't exercise at all |
| `song-links.spec.ts`          | The URL shapes a reader follows from a dance or tag (`/song/search/?dances=`, `v2-advanced-…` and `v2-filtersearch-…` filtersearch links), and the click path through `DanceModal`'s "List all" link and a `TagModal` option, each landing on a rendered song list | Read-only, so it can also run against a deployed site (`M4D_SANDBOX_URL=https://www.music4dance.net yarn test song-links`). Added after the 2026-12-26 outage, when these were the pages readers saw fail (see [deploy § Troubleshooting](../runbooks/deploy.md#troubleshooting)) |
| `voting.spec.ts`              | As the plain tester, cast a dance-rating vote on a song; verify the displayed total changes, and that after a reload the vote still reads as tester's own; undo via "Undo My Changes" | Core site purpose — matching music to dances is driven by these votes; also the plain-tier account's reason for existing (L1d)                                                 |
| `likes.spec.ts`               | As the plain tester, like a song then move it to the blocked list, reloading after each save to check the like still reads as tester's own; undo via "Undo My Changes" | Favorites/blocked lists are the core engaged-user feature; the reloads guard the private-account own-history case (see [user-name-visibility](../users-admin/user-name-visibility.md)) |
| `tagging.spec.ts`             | Add and remove a tag on a song via `TagListEditor`, removing after a reload; verify it round-trips through `Tag.fromParts`-style tag strings          | Second core write path; per CLAUDE.md, this also indirectly checks tag-string handling stays class-library-driven rather than manually parsed                                  |
| `custom-search.spec.ts`       | Build a dance+tag filter through the advanced/custom search UI; assert the resulting URL/query uses the expected filter shape | Guards the CLAUDE.md "always use the class library to build/parse filter strings" rule from the UI side — a manual-construction regression would show up here as a broken query, not just a passing unit test |

Each of these should be **one or two tests per file**, not a matrix — e.g. `auth.spec.ts` is
three short tests (one per tier) and the sign-in round trip, not a combinatorial sweep of every role-gated button.

### Added since: the rest of the public pages

| Spec | Exercises |
| ---- | --------- |
| `dance-details.spec.ts` | A dance's page: top ten, the link to its full list, its tag cloud; a dance group's page; an admin editing the description, and nobody else |
| `album.spec.ts` | From a song's album list to the album page and back; an unknown album |
| `tag-index.spec.ts` | The tag cloud's class filters, and a tag's song list |
| `new-music.spec.ts` | Recently added, changed and commented |
| `tempo-tools.spec.ts` | The tempo counter (clicks on a controlled clock, and a shared link) and the dance tempi table's filters |
| `add-song.spec.ts` | The sign-in prompt, the catalog search that comes before a music service, and saving a new song |
| `register.spec.ts` | Register, read the confirmation link from `local/mail`, confirm, sign in. Skipped when `M4D_SANDBOX_URL` is set, because the mail folder may be on another machine |
| `pages.spec.ts` | Every other page: it loads, its heading shows, and no script errors. Also that the admin pages turn other accounts away, and that an error message is shown as text. Add a new content page here |

Looking a song up on Spotify or Apple Music isn't covered (see the non-goals). Nor is the
`/tag/facets` admin page, whose counts come straight from an Azure Search facet query.

### Added since: individual artists

| Spec | Exercises |
| ---- | --------- |
| `artist-index.spec.ts` | `/song/artists`: browse by letter, search and follow a result through to the artist page, toggle single-song artists in and out, and the 301 from a bare `/song/artist` (both trailing-slash shapes) to the index |
| `song-artists.spec.ts` | Song details: each individual artist linked inside the credit, editing the derived list and handing it back to the splitter, and what the `canEdit` and roleless tiers can reach |

Both share `e2e/fixtures/artists.ts`, which is worth reading before adding more artist tests:

- `openArtistIndex` reloads until the page stops saying it is building. The index is a background
  snapshot ([individual-artists.md §9.2](../songs/individual-artists.md#92-the-cache)), so a cold sandbox
  serves that message for the first few seconds.
- `findSplitSong` locates a subject through the search UI (`searchString=feat.`) rather than naming
  a seeded artist, so the seed set can change underneath it.
- `contentHeading` scopes headings to `#body-content`. The sandbox reports its stand-in services as
  unavailable, so `ServiceStatusBanner` renders an accordion whose header is also an `<h2>` and an
  unscoped `getByRole("heading", { level: 2 })` hits a strict-mode violation.

Two things these tests had to be written around, both of which will bite the next author:

- **`getByRole(..., { name })` matches substrings.** `{ name: "Edit" }` also matches "Edit tags".
  Use `exact: true`.
- **Re-splitting happens server-side**, in the save hook. After saving an artist edit the client
  shows its own state, so anything asserting what was *stored* has to `page.reload()` first.

### Added since: shared-id review

`shared-ids.spec.ts` drives the [shared-id review](../songs/shared-id-review.md) as admin. Each
test makes its own pair of songs that share an ISRC, because nothing in the seed set does:
`POST /api/song` twice with different Spotify ids, then `PATCH /api/song/{id}` giving the second
the first's ISRC, which doesn't pass through the enrichment guard. Then **Queue existing shared
ids** queues the pair. Three things to know:

- `POST /api/song` assigns its own song id, whatever the body says, so the test finds the song
  through the search afterwards. The two songs also need distinct titles.
- The seed runs in the background, so the test reloads `/SharedIds` until the cluster shows up,
  looking on every page of the queue.
- The later song's title wins a merge, and the **If merged** proposal shows it. To prove a picked
  title is applied, pick the earlier song's.

### Sandbox prerequisites for these

`m4d.Sandbox` needs two things for artist features to do anything, both now in place:

- `"ArtistIndex": true` in its `appsettings.json`, or the pages 404 and the chips never render.
- The `artist-bot` pseudo user, seeded **before** the songs. The save hook is dormant until that
  account exists, so seeding songs first would store them unsplit and leave the artist pages
  working but empty.

**`playlist.spec.ts` was dropped from this table** (folded into the non-goals below) once
`PlayListController` was actually read: `Create`/`Update`/`BulkCreate*` are all
`[Authorize(Roles = SiteAdminRole)]`, and every mutating path calls `SpotifyAuthorization()` and
`MusicServiceManager` against a **real** Spotify playlist — there's no user-facing "add these
search results to a playlist" flow for an ordinary account at all, seeded or otherwise. The
seeded accounts have no Spotify identity to authorize with, so this was never testable here
without real third-party credentials; it already fell under "Anything touching live third-party
services" below, the Tier 1 table just hadn't caught up to that yet.

### Explicit non-goals for this suite

- **Anything touching live third-party services** (Google/Facebook/Spotify OAuth,
  `MusicServiceManager`'s enrichment path, **playlist creation/update** — `PlayListController`
  is `siteAdmin`-only and every mutating action authorizes against a real Spotify playlist).
  Already called out as a known non-goal of the sandbox itself
  (contributor-test-environments.md L1e) — no local server work makes this testable, and it
  shouldn't be worked around with real credentials in CI. `AddSpotifyWithResilience`'s
  degrade-cleanly behavior is exactly what Playwright would hit instead, which is fine — that's
  still real coverage of the resilience path, just not of Spotify sign-in itself.
- **Search relevance/ranking quality.** `SongIndexLocal` is explicitly disclosed as not
  representative of real Azure Search scoring. Tests should assert *which songs come back* and
  *in what order for an explicit sort field*, never "does the best match rank first."
- **Visual regression / pixel-diff testing.** Not requested, and a maintenance cost of its own;
  revisit only if a specific visual bug recurs.
- **Cross-browser matrix** beyond Chromium (see above) until there's a concrete reason.
- **Load/performance testing.** Different tool, different question.

### Tier 2 — reasonable follow-ups, not part of the first cut

The song-history viewer, and what the activity log, user administration and saved searches pages do
beyond loading (`pages.spec.ts` covers that much). None of these are core to "does music4dance match music to dances correctly" —
add them opportunistically when someone is already touching that area, not as a batch.

---

## Open Questions

- **Promotion to a PR-blocking check.** Start as `workflow_dispatch` + nightly; decide once it's
  been observed stable for a couple of weeks. No fixed date — a flaky gate is worse than no gate.
- **Whether stable seeded-song titles are worth adding.** Tests should locate songs through the
  real search UI (a `fixtures/songs.ts` helper, not hardcoded GUIDs copied from a console
  banner) so they survive reseeding changes — but if the ~400-song dataset's composition ever
  shifts in a way that breaks a specific filter assumption (e.g., "at least one WCS song with a
  tempo above X"), the cheap fix is a couple of dedicated fixture songs seeded specifically for
  e2e, not a hunt through the real dataset for a stable example. Not needed until it's actually a
  problem.
- **`/sandbox/reset`.** Still not built (contributor-test-environments.md's own open question).
  The answer for now is "tests clean up after themselves + serial execution". That held up while
  writing `song-artists.spec.ts`, but only just: a test that mutates a song and fails *before* its
  cleanup leaves the shared instance dirty, and the next run's failure looks like a product bug
  rather than residue. The tell is a first assertion about starting state failing. Restarting the
  sandbox is the current workaround, and it is the strongest argument yet for a reset endpoint.

---

## Related Documents

- [ci-cd-and-release](../infrastructure/ci-cd-and-release.md) — where the E2E workflow sits among the other GitHub checks
- [contributor-test-environments.md](contributor-test-environments.md) — `m4d.Sandbox`, seeded
  users, and `SongIndexLocal` search/filter/sort (L1f), all treated as prerequisites here
- [testing-patterns.md](testing-patterns.md) — serialized song format used by the sandbox's own
  seeding, useful background for understanding what a seeded song actually looks like
