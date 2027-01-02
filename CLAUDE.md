# music4dance.net — Claude Code Guide

## Project Overview

Web app matching music to competitive/social ballroom dance styles based on meter, tempo, and WDC/NDCA requirements.

## Stack

- **Backend**: ASP.NET Core (net10.0), C#
  - `DanceLib/` — domain models and business logic
  - `m4d/` — web app (controllers, views, config)
  - `m4dModels/` — data models and EF context
  - `SelfCrawler/` — manual-only web crawling tests. Never run them as part of a routine local
    test run or a CI check, and don't let them hold up other work. When the work is on SelfCrawler
    itself, or on what it checks, do run the `ErrorChecker` or `LinkChecker` test that covers it,
    by name with `--filter`. Run the `Indexer` tests, or the whole project unfiltered, only when
    explicitly asked. The `Indexer` tests that write to the live `pages` search index fail unless
    `M4D_CRAWL_WRITE_INDEX=true`; never set it yourself. (The weekly Page index workflow,
    `.github/workflows/page-index.yaml`, runs the indexer against production on its own; nothing
    else should run them automatically. The Error check workflow,
    `.github/workflows/error-check.yaml`, runs the error checker against `m4d-test` or production,
    when started by hand or by the Release workflow.)
- **Frontend**: Vue 3 + TypeScript, Vite, Vitest, Bootstrap 5 + SCSS
- **Package manager**: Yarn (not npm)

## Working Directory Conventions

`local/` at the project root is gitignored (except `local/.gitkeep`). Place all temporary files, scratch notes, PR drafts, and customer-supplied imports here — not in the project root or `architecture/`.

Architecture documents go in `architecture/`, organized by area folder with runbooks in
`architecture/runbooks/` and unimplemented proposals in `architecture/plans/`. Start from
`architecture/README.md` (the index) and follow `architecture/CONVENTIONS.md`: prefer updating an
existing doc over creating a new one, give every doc the header block, fold a plan into its
reference doc and delete it once it ships, and update the README index in the same PR as any
add/move/delete.

## Git Commit Conventions

Every commit must carry a DCO sign-off trailer:

```
Signed-off-by: David W. Gray <dwgray67@hotmail.com>
```

This repo's history (and its DCO check) requires it on every commit — a commit missing it will
fail that check. Add it with `git commit -s` (or `--amend -s`), which takes the name and address
from git config, rather than typing the trailer into the message: a Claude Code privacy plugin
refuses any command that contains the account's email address. This is a separate trailer from, and doesn't replace, the
`Co-Authored-By` line (and any other attribution trailer) that the session's own attribution
instructions specify, copied verbatim rather than with a hardcoded model name; a commit made from
this account should carry both. If you notice a pushed commit is missing the sign-off, amend it
(and force-push if already pushed, since history changes) rather than leaving it as-is.

## C# Standards

**Do NOT use nullable reference types** (`string?`, `object?`). The project has nullable reference types enabled at the compiler level but the convention is to avoid `?` annotations on reference types to prevent CS8632 warnings. Use regular types and check null explicitly.

- Prefer records for immutable data; use `readonly` fields
- Entity Framework code-first; use `JsonConstructor` for serialization
- Core domain objects (`Tempo`, `TempoRange`, etc.) are immutable classes
- **EF mapping goes in `DanceMusicContext.OnModelCreating`** (fluent API), not on the entity
  class: table names, keys, `HasMaxLength`, precision, defaults, indexes, and `.Ignore()` for
  computed properties (not `[NotMapped]`). Use data annotations on an entity only when they also
  drive validation (e.g. `[StringLength(..., ErrorMessage = ...)]` on a field bound to a form).

## TypeScript / Vue Standards

- Use `<script setup lang="ts">` Composition API throughout
- Avoid `any`; use `defineProps<Interface>()`
- **LF line endings required** in all `m4d/ClientApp/**` files (enforced by `.gitattributes`)
- **Icons**: Use `unplugin-icons` auto-imported components (`<IBiCheckCircleFill />`, etc.). **Never** use `<i class="bi bi-icon-name">`.
- **Bootstrap**: Always use `bootstrap-vue-next` components (`<BButton>`, `<BCard>`, etc.) over raw Bootstrap CSS/JS patterns.
- **PageFrame**: Every Vue page app (`src/pages/*/App.vue`) **must** wrap its template in `<PageFrame id="app" :title="...">`. Skipping it drops all site chrome (nav, footer, branding).
  `:title` may be left off when the page needs a heading PageFrame can't render (it shows `title` as
  plain text in its own `<h1>`), e.g. one with a link or other markup in it: the page then renders
  its own `<h1>` as the first thing in the slot. Don't pass `:title` as well, or the page gets two.
- **Functional style**: Prefer `map/filter/reduce/sort` over imperative loops.

### MPA Reactivity Pitfall

This is a Multi-Page Application. Many components load once and reuse instances via `:key="index"`. Values derived from props at setup time as plain variables become stale when the prop changes.

**Rule**: Any value derived from a prop must use `computed()`:

```ts
const foo = computed(() => props.bar.something); // correct
const foo = props.bar.something; // stale — wrong
```

When adding dynamic state to a page, audit all components in the render tree for this.

### Filter / Tag Construction

**Always** use the class library to build and parse filter strings. **Never** construct or parse them manually (string splits, template literals, etc.).

- Build dance filters: `new DanceQueryItem({ id, threshold, tags }).toString()`
- Build tags: `Tag.fromParts("International", "Style")`
- Parse dance queries: `DanceQueryItem.fromValue(str)`
- Parse tag strings: use `item.tagQuery.tagList.tags`

Format changes only need updating in one place; manual construction breaks silently.

## Build Commands

```txt
dotnet build                  # server (fails if dev server holds bin/obj locks — use `Server: Build (Unlocked)` task instead)
yarn install && yarn build    # client (includes type checking)
yarn lint                     # ESLint with auto-fix (local use)
yarn lint:ci                  # ESLint, no auto-fix, fails on any error OR warning (CI gate)
yarn type-check               # Vue TSC
```

**The server build must stay warning clean.** CI-SERVER builds with `-warnaserror`, so any new
compiler or analyzer warning fails the PR. Fix the warning rather than raising `NoWarn` at the
project level; when a warning is genuinely unavoidable (e.g. EF1001 for an internal EF API with no
public equivalent), scope a `#pragma warning disable` to the single line and say why in a comment.

Note that `dotnet build --no-incremental` maps to MSBuild's `Rebuild` target, and `m4d`'s
`clean-client` target deletes `wwwroot` after items have already been evaluated — so Rebuild fails
with a spurious "No file exists for the asset at ... `wwwroot/ads.txt`". Use separate `dotnet clean`
and `dotnet build` invocations when you need a from-scratch build.

## Testing

### Run Targets

| Task                          | Command                                  |
| ----------------------------- | ---------------------------------------- |
| Server tests (no SelfCrawler) | VS Code task: `Server: Test`             |
| Full suite                    | VS Code task: `Test All`                 |
| SelfCrawler (manual only)     | VS Code task: `Server: Test SelfCrawler` |

**Warning**: Running `runTests` without specifying files uses VS Code test explorer and discovers SelfCrawler, causing spurious Selenium failures. Always use the tasks above, or specify explicit `.ts` file paths for client tests.

**Dev server locks bin/\*.dll**: use VS Code tasks `Server: Build (Unlocked)` / `Server: Test (Unlocked)` — same commands, redirected to `local/build-out` via MSBuild `BaseOutputPath` so they don't collide with the locked files. Don't also redirect `BaseIntermediateOutputPath` — the default `obj/` still holds stale generated files that get double-compiled once `obj` is no longer excluded from the source glob.

### No Real User Names

**Never put a real user's user name or email address in anything checked in**: tests, fixtures, mock
data, code comments, docs, or commit and PR text. The repo is public, and git history keeps a name
after it's removed.

- Use made-up names (`jane.doe`, `bob`). `dwgray` (the site owner) and pseudo-users
  (`batch`, `tempo-bot`) are fine.
- Song histories copied from production, the search index, a backup or the logs carry real names in
  `User=` and `UserProxy=`. Replace them before saving the data as a fixture, and check the diff for
  any that are left.
- Regenerate `dance-environment-fallback.json` only with the admin **Export fallbacks** action, which
  replaces user names with account GUIDs.

### Code in Both Languages

Some logic is written in both C# and TypeScript: `SongFilter` and its query classes, `SongQuery`, song
replay and artist names. **A change to what one of these does must be made on both sides, with a case
in the JSON file that both test suites run** (`m4d/ClientApp/src/models/__tests__/`, listed in
`architecture/dev-testing/testing-patterns.md`). If the difference is deliberate, the case says why.
After a change to search code, also run `node scripts/compare-search-models.mjs`.

### Server Test Patterns

**Song creation** — use the serialized format, not direct property assignment:

```csharp
// Correct
var song = await Song.Create(".Create=\tUser=dwgray\tTitle=My Song\tTempo=180.0\tDanceRating=SLS+1", dms);
```

See `architecture/dev-testing/testing-patterns.md` for full format reference.

**Moq vs TestSongIndex**:

- **Moq** — unit tests needing full isolation; force return values/exceptions; default in `DanceMusicTester`
- **TestSongIndex** (spy) — integration tests where you need real behavior AND parameter verification (e.g., verifying `EditSong` was called with exact values)

### Client Test Patterns

- Run with `--run` flag (not watch mode)
- When testing components that use `bootstrap-vue-next`, register real components in `global.components` rather than stubbing them — stubs prevent slot content from rendering
- Icons render as inline SVGs; assert on `svg` presence or button attributes, not stub tag names
- Mock `getMenuContext()` via `vi.mock` (not `window.menuContext`) — it caches a module-level singleton

## Domain Notes

- Tempo is measured in **MPM** (Measures Per Minute) as the primary unit; BPM and BPS are secondary
- Each dance has a specific tempo range; same music can match multiple dances
- Organizations (NDCA, DanceSport) may define different tempo requirements for the same dance
- Dance IDs are three-letter mnemonic codes (e.g., `WCS`, `SWZ`), defined in `m4d/ClientApp/src/assets/content/dances.json`. Kebab-case, lowercase-hyphen slugs (e.g., `american-rhythm`) are used for style/category page URLs, not dance IDs.
