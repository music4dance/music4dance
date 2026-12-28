# Partner API (m4d-api)

**Type:** Reference
**Status:** Current. Live on test and production; the first partner (`danzq`) is on the test API, and its production key is the last step of [add-a-partner](../runbooks/add-a-partner.md). Longer-period usage is proposed in [partner-api-usage-history](../plans/partner-api-usage-history.md).
**Last verified:** 2026-12-21
**Code:** `m4d-api/` (Azure Functions project: `/v1/health`, and `/v1/songs/resolve` behind partner API keys, a per-client rate limit, a daily cap and a soft daily limit that only warns, with lookups that don't match exactly sent to the unmatched queue), with infrastructure, alerts, the deploy script and the alias repoint script in `m4d-api/infra/` and unit tests in `m4d-api.Tests/`. The web app's side (key pages, usage page, unmatched-queue drain, review page and the partner's read-only lookups page) is under `m4d/PublicApi/` and `m4d/Controllers/PartnerKeysController.cs`. Reads the index built by `m4dModels/SongIndex.cs`, guarded by `m4dModels.Tests/PartnerApiIndexContractTests.cs`.

The partner API lets a third-party app's backend look up a recognized track and get back its
dances and tempo. The first partner is an app that sells its own subscription; its backend calls
music4dance server to server with one confidential API key.

It runs **outside the ASP.NET web app**, as a small Azure Functions app on the Flex Consumption
plan that queries the Azure Search index directly with managed identity. It reads no SQL,
materializes no `Song`, and never calls the web app, so a music4dance.net outage (a deploy,
memory pressure, attack mitigation, SQL trouble) doesn't take the partner's app down with it.
The web app is only where keys are issued and where lookups that didn't match are reviewed.

**Service level:** best effort, no SLA, the same as the website. The standalone host doesn't
change that; it makes best effort *credible* for a paying partner by keeping ordinary web-app
trouble from becoming partner-visible downtime.

Why it's built this way, and how it compares with the in-app API that
[public-api-authorization](../plans/public-api-authorization.md) started, is at the end:
[Design background](#design-background-the-standalone-host-vs-the-in-app-api).

---

## Architecture

```txt
 Third-party app (on the user's device)
      │  (subscription checked by the partner)
      ▼
 Partner's backend  ── caches results ──┐
      │ HTTPS, Authorization: Bearer m4d_live_…
      │
      │   Cloudflare DNS (music4dance.net zone)
      │   • api → CNAME to the function, DNS only (grey cloud):
      │     no proxy, no Bot Fight Mode, Azure managed certificate
      │   • www, @ → proxied through Cloudflare's edge to the web app
      ▼
 api.music4dance.net  (custom domain, DNS straight to the function; not via the web app or Cloudflare's proxy)
 ┌─────────────────────────────────────────────────────────┐
 │ m4d-api  (Azure Functions, Flex Consumption, .NET 10)    │
 │  • key check → per-client limiter → resolve             │
 │  • in-memory result cache (10 min hits, 1 min misses)   │
 │  • DanceLib + bundled dances.json for names             │
 └──────┬──────────────────────┬──────────────────────┬────┘
        │ managed identity     │ managed identity     │ managed identity
        │ Search Index Data    │ Storage Table/Queue  │ Key Vault Secrets
        │ Reader only          │ Data Contributor     │ User (read)
        ▼                      ▼                      ▼
 Azure AI Search          Storage account        Partner-keys vault
  alias songs-api-prod     (the function's own)   • key-{keyId}: key hash
   → songs-prod-3          • usage table          • client-{id}: limits
                           • unmatched queue              ▲
                                  │                       │ Secrets Officer:
                                  ▼ drained when up       │ issue and revoke only
                           music4dance.net ───────────────┘
                            admin review, partner API keys page
                            (msc4dnc, behind Cloudflare's proxy;
                             developers reach it through www)
```

The web app appears only at the bottom: as the consumer of the unmatched queue, and as the place
keys are issued and revoked. Nothing on the request path touches it, and neither does
Cloudflare's proxy: Cloudflare hosts the zone's DNS, but `api` is a DNS-only record, so a
Cloudflare edge problem or a Bot Fight Mode challenge reaches the web app's visitors, not the
partner. The song links the resolve response builds (`www.music4dance.net/song/details?id=…`) do
go through Cloudflare, but those are for people, not the partner's backend.

### Endpoints

```txt
POST /v1/songs/resolve    resolve one recognized track
GET  /v1/health           unauthenticated liveness; checks Search reachability (cached 30s)
```

One track per call, matching live recognition. All the ids the caller supplies (ISRC, Apple
Music, Spotify) go into **one** `ServiceIds/any(id: search.in(id, 'R:…,I:…,S:…'))` query, the
same pattern as the playlist ISRC fallback. Only a miss on every id falls through to title and
artist search, so most calls cost one Search query and fuzzy ones cost two. Some ISRCs are stored
lowercase in `ServiceIds` and `search.in` is case-sensitive, so the id query sends both cases.

Request: `isrc`, `appleMusicId`, `spotifyId`, `title`, `artist`, and optional `durationSeconds`
(Apple Music catalog data includes duration, looked up by Apple Music id).

---

## Match results and evidence

An id match and a title/artist match are different kinds of answer, and the response makes that
impossible to miss. The API **doesn't hide fuzzy matches and doesn't decide for the user**. It
returns candidates with the evidence it used, plus a suggested confidence level. The
third-party app decides whether to show a result, ask "Is this the song?", or say nothing.

```json
{
  "match": "exact",            // "exact" | "ambiguous" | "fuzzy" | "none"
  "method": "isrc",            // isrc | appleMusicId | spotifyId | titleArtist; null for ambiguous and none
  "candidates": [
    {
      "songId": "3f2a…",
      "songUrl": "https://www.music4dance.net/song/details?id=3f2a…",
      "title": "Blue Bayou",
      "artist": "Linda Ronstadt",
      "lengthSeconds": 231,
      "beatsPerMinute": 178,    // beats (not bars or measures) per minute
      "meter": "4/4",
      "danceRatings": [
        { "danceId": "WCS", "danceName": "West Coast Swing", "weight": 12,
          "beatsPerMinute": 119, "styles": [] }
      ],                        // empty when the song has no confirmed dances yet
      "matchedBy": ["isrc", "appleMusicId"],   // present only for id matches
      "evidence": {             // present only for fuzzy candidates
        "titleMatch": "normalized",   // exact | normalized | partial | none
        "artistMatch": "exact",       // exact | normalized | partial | none
        "lengthDeltaSeconds": 2,      // null when either side has no length
        "confidence": "high"          // server's suggestion: high | medium | low
      }
    }
  ]
}
```

- **Exact** returns one candidate. If several songs share the id (duplicates awaiting merge), it
  returns the one with the most confirmed dance votes (`dance_ALL/Votes`). Songs linked through a
  shared id count as one recording: a song carrying both the ISRC and the Apple id ties an
  ISRC-only duplicate and an Apple-only duplicate together. `matchedBy` lists every supplied id
  that points at it.
- **Ambiguous** means the supplied ids point at different songs with no id in common (say, the
  ISRC at one recording and the Apple id at another). Rather than recommend dances for what may
  be the wrong version, the API returns one candidate per recording, each with its own
  `matchedBy`. The ISRC's song comes first, since the ISRC identifies the recording, then Apple
  Music, then Spotify. The partner shows it as an uncertain match.
- **An id match doesn't need confirmed dances.** A song an id identifies is returned even if it
  has no confirmed dances yet, with an empty `danceRatings`, rather than falling through to a
  title search. The partner can show "No dances yet" and link to the song page, where users can
  add them.
- **Fuzzy** returns up to 3 candidates, in Search's ranking order, each with `evidence`. Title
  search keeps the confirmed-content filter (below), so it only suggests songs that have dances.
- **Unrelated hits aren't candidates** (`MatchEvidence.Unrelated`, 2026-12-20). The title search
  matches any of the words, so for a track the catalog doesn't have it used to return three songs
  that only shared a word with it ("Spanish Rice" for "Rice Rice Baby"), as a `fuzzy` result. The
  first partner's test traffic was mostly that. The resolver asks Search for 10 hits
  (`SongResolver.TitleSearchSize`) and keeps the first 3 that aren't unrelated, meaning a title
  that doesn't match at all, or one that matches only in part by an artist that doesn't match at
  all. When none are left, the result is `none`. An exact title by another artist (a cover) and
  a partial title by the same artist (a live version, a remaster, a `feat.` credit) stay, as
  `low` or `medium`. Matching errs toward keeping a hit: an artist pair that shares a name
  ("Simon & Garfunkel" and "Paul Simon", "Bruno Mars & Mark Ronson" and "Mark Ronson, Bruno
  Mars") is `partial`, not `none` (`MatchEvidence.ArtistMatch`; filler words such as "the",
  "band" and "orchestra" don't count).
- **None** has no candidates.

**Confidence** (`m4d-api/MatchEvidence.cs`). Title and artist are each compared as `exact`
(ignoring case and surrounding space), `normalized` (the same letters and digits once accents,
apostrophes and punctuation are dropped, along with the joining words "and", "feat", "ft" and
"featuring", so "Don't" matches "Dont" and "Simon & Garfunkel" matches "Simon and Garfunkel"), `partial` (one contains the other) or `none`.

- `low`: a `partial` or `none` title, or a `none` artist. A title that only contains the other
  ("Blue Bayou" against "Blue Bayou (Live)") may be a version at another tempo, and the text
  alone can't tell.
- `high`: an `exact` or `normalized` title and artist, and a length within 15 seconds
  (`MatchEvidence.LengthTolerance`) or no length to compare (`MatchEvidence.SameSong`).
- `medium`: anything else, such as a `partial` artist (`feat.` credits), or the same title and
  artist more than 15 seconds apart.

**Length grades the match with the same 15-second tolerance as the shared-id review**
(`SharedIdMatcher.LengthTolerance`; `m4d-api` keeps a copy, since it doesn't reference
`m4dModels`, so change the two together). For music4dance two recordings are the same song when they dance the same: a
remaster or a regional release is within a few seconds and counts as the same song. A live take
or an extended mix further apart may still dance the same, but the length can't say so, so it's
`medium` rather than `high` and isn't attached without a person. Tempo is the real test; see
[Open questions](#open-questions).

The confidence levels are guidance and part of the contract only as "high means more likely than
medium." The `evidence` fields and each candidate's `lengthSeconds` are stable, so the partner can
apply its own rule and we can change ours.

**Tempo units.** Every tempo in the API is in **beats per minute**: the count of beats (quarter
notes in 4/4) per minute, not bars or measures per minute. "BPM" is sometimes used for *bars*
per minute, especially in Europe, so the field is spelled out as `beatsPerMinute` and
partner-facing docs spell it out too. A 4/4 song at 120 beats per minute is 30 bars per minute.
The site shows MPM (measures per minute) for some dances, but the API doesn't convert: it returns
the index value as stored, so the unit is the same whether or not the song has a `meter`, and
partners divide by the meter if they want bars.

**Styles.** `danceRatings[].styles` is the dance's `StyleTags` (e.g. `International`). Other tag
categories aren't exposed.

**Confirmed content only.** Title search applies the confirmed-content cruft filter from
`AddCruftInfo` ([SongIndex.cs:1529](../../m4dModels/SongIndex.cs#L1529)) in its simplified form,
`DanceTags/any() and dance_ALL/Votes ne null`, so fuzzy suggestions never include songs with no
dances or only unconfirmed ones. The id query doesn't apply it (see above). Unconfirmed-only dance
ratings are left out of `danceRatings` either way.

Every `ambiguous`, `fuzzy` and `none` result goes to the unmatched queue for review, with its
candidate song ids (see [Reviewing unmatched ids](#reviewing-unmatched-ids)).

---

## What it reads from the index

`DocumentFromSong` ([SongIndex.cs:2135](../../m4dModels/SongIndex.cs#L2135)) writes these
top-level fields: `SongId`, `Title`, `Artist`, `Length`, `Tempo`, `ServiceIds`, `TempoTags`, and
a complex field per dance, `dance_{ID}`, with `Votes`, `Tempo`, `TempoTags`, `StyleTags`, and
`OtherTags`. They cover the whole response:

| Response field | Index source |
| --- | --- |
| `title`, `artist`, `lengthSeconds` | Top-level fields |
| `beatsPerMinute` | Top-level `Tempo`, which is stored as **beats per minute** (`Song.Tempo`; imports map a `BPM` column to it). Returned unconverted. |
| `meter` | Derived from `TempoTags` containing `4/4`, `3/4`, or `2/4`. This mirrors `Song.Meter` ([Song.cs:4682](../../m4dModels/Song.cs#L4682)). |
| `danceRatings[].weight` | `dance_{ID}/Votes`. `-1` is the unconfirmed-only sentinel ([SongIndex.cs:2246](../../m4dModels/SongIndex.cs#L2246)); excluded. |
| `danceRatings[].beatsPerMinute` | `dance_{ID}/Tempo`, also beats per minute (already falls back to song tempo at index time) |
| `danceRatings[].styles` | `dance_{ID}/StyleTags` |
| `match.method` | Which requested id appears in the returned `ServiceIds` |
| `evidence` | `Length`, `Title`, `Artist` |
| `songUrl` | Built from `SongId`: a "View on music4dance" deep link the partner app can show |
| `danceName` | `dances.json`, bundled into the function and loaded with `DanceLib`'s `Dances.Load` |

So the function never touches `Properties`, the compressed property log. That matters for three
reasons:

1. It removes the heaviest dependencies: `m4dModels`, `DanceMusicService`, `DanceStats`, and EF.
2. `Properties`, `Users`, and `Comments` contain usernames and user text. A strict `$select`
   whitelist means they never leave the search service.
3. The function is a few hundred lines, not a second copy of the domain model.

**Constraint this accepts:** the API contract is limited to what the index holds. A future
response field that exists only in the property log needs an index field first (additive, via
`AddMissingIndexFields`, per [individual-artists.md](../songs/individual-artists.md) §5).

### Index coupling: alias plus contract test

The function follows index version cutovers
([search-index-versioning.md](../search/search-index-versioning.md)) without redeploying and
without reading m4d's config.

- **Index alias.** `songs-api-prod → songs-prod-3` and `songs-api-test → songs-test-3`.
  [search-index-breaking-migration](../runbooks/search-index-breaking-migration.md) repoints them
  with `m4d-api/infra/repoint-alias.ps1` (test with the test index, production after
  verification). Alias updates propagate within about 10 seconds, and Search refuses to delete
  an index an alias still points at, which is a useful guard against pulling the rug out.
- **Index-scoped role follows the index, not the alias.** The function's Search Index Data
  Reader role is assigned on the index itself (Search indexes aren't ARM resources, so
  `m4d-api/infra/deploy.ps1` does it, not Bicep). The cutover step is therefore: grant the
  function's identity the role on the new index, *then* repoint the alias. In the other order the
  API gets 403s (a 503 to the partner) until the role is granted. `repoint-alias.ps1` does both
  in that order, waits for the role in between, and checks `/v1/health`, which queries through the
  alias.
- **Field-name constants.** The function doesn't reference `m4dModels`, which would drag in EF and
  most of the app. Its field names are copied into `m4d-api/IndexFields.cs`, a dependency-free
  file.
- **Schema contract test.** `m4dModels.Tests/PartnerApiIndexContractTests.cs` links
  `IndexFields.cs` and checks it against `SongIndex.BuildIndexFields()`. It checks that every
  field the API selects exists, that `Title` and `Artist` are searchable and the filtered fields
  filterable, and that every dance's `dance_{ID}` field has the subfields the API reads. It runs
  in CI-SERVER, so an index change that would break the API fails the web app's PR, not the
  partner in production.
- **Shared files.** `MatchEvidence.cs` is pure (strings in, evidence out). The web app links it,
  with `PartnerKeyFormat.cs`, `PartnerUsage.cs` and `UnmatchedTracks.cs`, so both sides apply the
  same rules.

---

## Authentication: API keys

The partner's backend sends `Authorization: Bearer m4d_live_…`, never a query string, so keys stay
out of access logs. The key never goes in the partner's client app: anything shipped to devices
can be extracted. (Why API keys rather than tokens from the web app's OpenIddict server: see
[Design background](#authentication-why-not-the-web-apps-tokens).)

### Key format

```txt
m4d_live_7KQ2M9XA4PZT_hR3v…(43 chars)
└──┬───┘ └────┬─────┘ └─────┬──────┘
 prefix     keyId         secret
```

- **Secret:** 32 bytes from `RandomNumberGenerator`, base64url (256 bits).
- **keyId:** a short random id. Not secret; it names the key in logs, the vault, and admin pages.
- **Prefix:** `m4d_test_` or `m4d_live_`, so the environment is visible and a leaked key is easy to
  spot in a repo or log.
- **Stored value:** SHA-256 of the whole key. A slow hash (bcrypt, PBKDF2) only helps with
  low-entropy passwords; against a 256-bit random key it adds per-request latency for nothing.

The web app generates the key and shows it **once**. It never stores the key.

### Issuing and handing over keys

Keys are issued from music4dance.net, so the key never passes through email or through the site
admin. Steps for an admin are in [add-a-partner](../runbooks/add-a-partner.md).

1. An admin links the partner developer's music4dance account to a client record (name, limits),
   which grants it the `partnerDeveloper` role.
2. The partner developer signs in, opens the API keys page, generates a key with a label, and
   copies it from the one-time display.
3. Rotation: at most two active keys per client. Generate a new one, deploy it, revoke the old
   one. Admins can revoke any key.

When the web app is down, keys can't be issued or revoked, but existing keys keep working.

- **Admin page** `/PartnerKeys/Clients` (`siteAdmin`, linked from the admin index): add clients
  (the client id is permanent, since it names the vault secret and the usage rows), edit name,
  limits and disabled status, link and unlink developer accounts by user name or email, and
  generate or revoke any client's keys. Linking grants `partnerDeveloper`; unlinking from the last
  client removes it. Keys a developer issued stay active after unlinking.
- **Developer page** `/PartnerKeys` (`partnerDeveloper`, linked from the account pages): the
  developer's clients and keys, a label field, Generate and Revoke. The new key appears once on a
  `no-store` response that isn't redirected, so it never sits in a URL, `TempData` or the
  database.
- **Tables** (migration `PartnerApiKeys`): `PartnerClients` (id, name, limits, disabled),
  `PartnerDevelopers` (client and account), `PartnerApiKeys` (keyId, client, label, created and
  revoked, with who). SQL holds metadata only; neither the key nor its hash goes in the database,
  and the function never reads SQL.
- **Order of writes:** issuing writes the vault, then SQL; if SQL fails the vault secret is
  disabled again. Revoking disables every version of the vault secret (without reading it), then
  marks the row revoked. Saving a client writes its config secret, then SQL.
- **Code:** `m4d/Controllers/PartnerKeysController.cs`, `m4d/PublicApi/PartnerKeyService.cs`,
  `m4d/PublicApi/PartnerKeyVault.cs`, and `m4d-api/PartnerKeyFormat.cs` linked into `m4d`, so the
  issuer and the validator share one key format.
- **Configuration:** `PartnerApi:KeyVaultUri` (the environment's partner-keys vault) and
  `PartnerApi:Environment` (`live` for `m4d_live_` keys, anything else for `m4d_test_`):
  `https://m4d-api-keys-test.vault.azure.net/` and `test` for `m4d-test`,
  `https://m4d-api-keys.vault.azure.net/` and `live` for `msc4dnc`. Without a vault URI the pages
  still issue keys and show the `az keyvault secret set` command for an admin. Locally, the site's
  development service principal has no role on either vault; run with `--AZURE_CLIENT_ID=` to
  fall back to your own `az login`.
- **By hand:** `m4d-api/infra/new-key.ps1 -Environment test|prod` issues (`-ClientId`, optionally
  `-Name` and limits to write the client secret, `-OutFile` to keep the key off the screen), lists
  (`-List`) and revokes (`-Revoke keyId`) keys with the same vault writes as the web app's page.
  Function app settings are the wrong place for keys even by hand: every change restarts the app
  (a cold start), and a deploy can overwrite them.

### Where the hashes live: a dedicated Key Vault

Hashes and per-client limits are in a **small Key Vault used only for partner keys**, one per
environment, in RBAC mode. The site's `music4dance` vault grants permissions on the whole vault:
reading it would expose every site secret to the function, and writing to it would let the web
app overwrite any of them. A separate vault per environment also means the test site can't mint
production keys.

| Identity | Role on the partner-keys vault |
| --- | --- |
| Web app managed identity | Key Vault Secrets Officer (issue and revoke) |
| Function app managed identity | Key Vault Secrets User (read) |

| Secret | Value | Notes |
| --- | --- | --- |
| `key-{keyId}` | SHA-256 hash (hex) | Tag `client`; the secret's expiry date gives optional key expiry; disable or delete to revoke |
| `client-{clientId}` | JSON: name, rate, burst, `dailyCap`, `softCap`, status | Limits change without a function restart or redeploy |

The hash isn't really secret, since the key can't be recovered from it. What needs protecting is
who can *add* an entry, and the vault's RBAC and audit log cover that.

**Cost.** Standard Key Vault has no monthly fee; secret operations are **$0.03 per 10,000** (West
US retail price, checked 2026-11-01). The 5-minute refresh is ~9,000 operations a month per
running instance, about $0.03. The cache is what keeps it there: a vault read on every request at
20 req/s would be about $155 a month.

### Validation in the function

`PartnerKeyFormat.cs` (format and vault layout, shared with the web app), `PartnerKeyStore.cs`
(the cache), and `PartnerGate.cs` (the per-request checks).

- `AuthorizationLevel.Anonymous` on the endpoints. `PartnerGate.Admit` runs first in each
  authenticated function, so the client id is available to the rate limiter, the usage table, and
  logs. It's a call rather than worker middleware, so it can be unit tested on a plain
  `HttpRequest`. The platform's built-in function keys aren't used: they're stored in plaintext
  in the function's Storage account and carry no client identity.
- On startup and then every 5 minutes, the function lists the vault's secrets and reads only
  those that are new or changed (the list returns versions and dates, not values). Disabled
  secrets are dropped without being read. A key past its secret's expiry date is rejected even
  before the next refresh. A malformed client secret keeps the client's previous config rather
  than locking it out.
- Per request: parse the keyId, look it up in memory, SHA-256 the presented key, compare with
  `CryptographicOperations.FixedTimeEquals`. **An unknown keyId gets 401 without a vault call**,
  so junk keys can't be used to load the vault.
- A key-shaped value anywhere in the query string gets 400, even alongside a valid header.
- The keys load in the background when an instance starts. A request that wakes a cold instance
  (Flex scales to zero within 5 minutes) waits up to 10 seconds for that first load instead of
  being refused.
- After startup a vault outage doesn't matter: the cache keeps working, and only new keys and
  revocations wait. An instance that starts during an outage has no keys and returns 503 with
  `Retry-After: 30` after the 10-second wait, retrying the vault every 15 seconds.

| Status | When |
| --- | --- |
| 400 | A key in the URL |
| 401 | No `Authorization: Bearer` header, or a malformed, unknown, revoked, expired or wrong key (`WWW-Authenticate: Bearer`) |
| 403 | The key's client is `disabled` |
| 429 | Over the daily cap (`Retry-After` until UTC midnight) or the rate limit (`Retry-After` until the next token) |
| 503 | No keys loaded within 10 seconds of the instance starting, or Search unavailable |

---

## Limits and usage

All of this goes to the function's own Storage account, never SQL.

- **Per-client rate limit** (`ClientRateLimiter.cs`). The main throttle: a token bucket in memory
  per instance, with a sustained rate and a burst size per client, read from the client's
  `client-{clientId}` secret. With two instances a client can get up to twice its rate; the
  instance cap bounds that.
- **Defaults.** A client secret is JSON like
  `{"name":"…","ratePerSecond":5,"burst":20,"dailyCap":100000,"status":"active","softCap":25000}`.
  Any limit it leaves out, or every limit for a key whose client has no secret, comes from the app
  settings `PARTNER_DEFAULT_RATE`, `PARTNER_DEFAULT_BURST`, `PARTNER_DEFAULT_DAILY_CAP` and
  `PARTNER_DEFAULT_SOFT_CAP` (20, 50, 100,000 and 25,000 when unset). The built-in values live in
  `m4d-api/PartnerUsage.cs`, which the web app links so its pages show the same numbers.
- **Hard limits and the soft limit.** The rate, burst and daily cap are hard: past them the API
  answers `429`. They're sized to protect the shared Search service, not to ration a partner, so a
  partner app should never hit them in normal use. The **soft limit** (25,000 calls a UTC day by
  default) refuses nothing. Crossing it logs `Client {Client} passed its soft daily limit` once a
  day, which drives an alert, and highlights the day on the usage page. It's the cue to talk to
  the partner about volume while there's still 4× headroom below the hard cap. The web app refuses
  a soft limit at or above the client's daily cap.
- **Daily cap** (`UsageMeter.cs`). Counts are kept in memory and flushed to Table Storage every 30
  seconds, which also reads back the totals other instances flushed. When the day's total reaches
  the client's `dailyCap`, the API returns `429` with `Retry-After` until UTC midnight. Across
  instances it's accurate to within one flush interval, which is fine for a cap meant to catch
  runaway bugs.
- **Limit warnings are logged once per episode**, not per refused request: the daily cap and the
  soft limit once per client per day on an instance, the rate limit once per client per minute.
- **Max instance count.** A backstop on cost and Search load, not the primary throttle.
- **Usage table.** Table `usage`, one row per client and UTC day (PartitionKey client id, RowKey
  `yyyy-MM-dd`), with a column per result (`exact`, `ambiguous`, `fuzzy`, `none`) and `total`
  (results only, which is what the cap reads). Refusals are counted apart from the total: `limited`
  is every request the rate limit or cap turned away, `capLimited` is the part the cap turned away
  (the rest is the rate limit's), and `rateLimitedMinutes` counts the minutes in which an
  instance's rate limit refused at least one request. With two instances one minute can count
  twice. Rows written before 2026-11-23 have only `limited`. The column names are in
  `UsageColumns` (`m4d-api/PartnerUsage.cs`). Instances update a row with ETag optimistic
  concurrency, so their counts add up. This is the self-verifying volume number for a tiered-fee
  settlement, with no sampling problem, unlike counts from Application Insights. There are no
  per-subscriber ids; settlement uses these volumes or the partner's own sales reporting.

Storage failures **fail open**: the counts stay in memory and go out with a later flush, and the
cap keeps working from what each instance has seen, so during an outage it's per instance rather
than shared. A Storage blip doesn't become a partner outage.

### The 30-day usage page

`/PartnerKeys/Usage?clientId=…` shows a client's last 30 UTC days, read straight from the usage
table. The same page serves both audiences:

- **Admins** (`siteAdmin`) open it from **Usage** on any client's card on `/PartnerKeys/Clients`.
- **The partner's developers** (accounts linked to the client, with `partnerDeveloper`) open it
  from **Usage, last 30 days** on `/PartnerKeys`. `CanManage` is the same check that guards their
  keys, so a developer only ever sees their own client's usage.

The page leads with the 30-day total and daily average, the busiest day, the days over the soft
limit, and the requests turned away (by the rate limit, with the minutes it bit, and by the daily
cap). Then it lists the client's limits (marked when they're the defaults) and a row per day with
the counts per result, a bar, and the refusals. Days past the soft limit are yellow, days that
reached the cap red, and today is marked as still filling in.

- **Code:** `m4d/PublicApi/PartnerUsageReader.cs` (`IPartnerUsageReader`, `PartnerUsageDay`, and
  `PartnerUsageReport`, which fills days without a row with zeros), `PartnerKeysController.Usage`,
  `m4d/Views/PartnerKeys/Usage.cshtml`.
- **Access:** the web app's identity has **Storage Table Data Reader** on the API's storage account
  (`webAppUsageReader` in `m4d-api/infra/main.bicep`). It reads the table; only the function
  writes it.
- **Configuration:** `PartnerApi:UsageTableUri`, the API storage account's table endpoint:
  `https://m4dapitest.table.core.windows.net/` for `m4d-test` and
  `https://m4dapiprod.table.core.windows.net/` for `msc4dnc` (the bicep outputs it as
  `usageTableUri`). Without it the page says there's nothing to show. It's read at startup, so
  restart after setting it.
- **Freshness:** instances flush every 30 seconds, so today's row runs up to a minute behind.

The table keeps every day, so longer views need no new data; the options are in
[partner-api-usage-history](../plans/partner-api-usage-history.md).

---

## Reviewing unmatched ids

Every lookup that doesn't match exactly is queued for review, so an admin can attach the
partner's ids to the right song (the next lookup is then exact) or add the song. The three
results need different reviews:

| Result | What the reviewer decides | Where it goes |
| --- | --- | --- |
| `ambiguous` | The partner's ids for one track (say its ISRC and its Apple id) point at different catalog songs. Are those songs the same recording? | `SharedIdCandidates`, reviewed on [Shared id review](../songs/shared-id-review.md) |
| `fuzzy` with an Apple Music or Spotify id | Which candidate, if any, should carry the partner's ids | `PartnerUnmatchedTracks`, `Pending` |
| `none` with ids | Whether to add the song | `PartnerUnmatchedTracks`, `Pending` |
| `fuzzy` with only title and artist, or an ISRC | Nothing to attach; whether the song found is the right one, for the most requested | `PartnerUnmatchedTracks`, `Found` |
| `none` with only title and artist | Nothing to attach; it only counts demand | `PartnerUnmatchedTracks`, `Pending` (Dismiss is the only action) |

**`ambiguous` reuses the shared-id queue.** The resolver groups songs that share a supplied id as
duplicates of one recording, which the shared-id seed already queues. It reports `ambiguous` only
when the supplied ids land on songs with no id in common, a pair the seed can't see. The drain
records each pair with `SharedIdLog.Record`: the supplied ids each song holds (spelled `R:…`,
`I:…`, `S:…`), source `Partner API ({clientId})`, and the partner's title, artist and duration
as the detail. The review page works unchanged: it highlights the ISRC on one song and the Apple
id on the other, **Merge checked** and **Not the same** do the right thing, and a rejected pair
stays rejected, so repeat lookups don't queue it again.

**`fuzzy` and `none` have their own table**, since they have at most one catalog song in play and
the action is to attach ids or add a song, not to merge.

### The function side

- `UnmatchedRecorder` (`m4d-api/UnmatchedQueue.cs`) takes every `ambiguous`, `fuzzy` and `none`
  result after it's counted. It only touches memory on the request path. It keeps one entry per
  track and client, with the latest lookup's result and candidates and a count, and
  `UnmatchedFlusher` sends them to the Storage queue `unmatched` every 5 minutes and on shutdown.
  A popular miss is one message per interval per instance, not one per call.
- A Storage failure keeps the entries for the next flush (fail open, like the usage meter). A
  flush stops at its first failed send and logs one warning. The buffer takes at most 5,000 new
  tracks; past that, new tracks are dropped until the next flush, with one warning. Tracks put back
  after a failed send always go back, even past that limit.
- **Message:** `UnmatchedMessage` in `m4d-api/UnmatchedTracks.cs`, linked into the web app:
  client, result, the partner's ids (ISRC normalized to uppercase without dashes), title, artist,
  duration, the candidates (song id and, for `ambiguous`, `MatchedBy`), the count, and first and
  last seen. Base64-encoded JSON, with no expiry, so the queue just grows while the web app is
  down. A track's **key** is its ids (`R:…,I:…,S:…`), or `T:title|artist` when it has none.

### The drain

`m4d/PublicApi/PartnerUnmatchedDrain.cs`. `PartnerUnmatchedDrainService` runs every 15 minutes on
a web app with `PartnerApi:UnmatchedQueueUri` set, and the review page drains up to 5 batches of
32 when it opens. A message is deleted only after its rows are saved.

- **Outages** (Storage, SQL, Search, timeouts; `PartnerUnmatchedDrain.IsOutage`) stop the batch and
  leave the message for the next drain. They never drop it, however many times it has been
  received.
- A message that can't be read is dropped at once. One that fails for any other reason on its 5th
  receive is dropped too. Both log a warning.
- If the delete fails after the save, the message still counts as done. It comes back and is
  counted again, which overstates demand slightly but loses nothing.
- Songs are looked up with `SongIndex.FindCurrentSongs`: one query by `SongId` and one by
  `AlternateIds` for the songs merged since. A song that's gone is left out, and an `ambiguous`
  pair that's now one song is skipped.
- `fuzzy` and `none` become a row in `PartnerUnmatchedTracks`, unique on the key. A repeat adds its
  count to `Requests`, the latest lookup's result, candidates and client win, and missing ids fill
  in. A resolved row keeps counting but keeps its status.
- An open row's status follows its latest lookup: `Found` when that was `fuzzy` with no Apple
  Music or Spotify id (nothing to attach), `Pending` otherwise. So a miss whose song is added later
  moves to `Found` on its own when partners next look it up, and goes back to `Pending` if a lookup
  misses again. A `Checked` row goes back to `Pending` when a lookup misses; `Dismissed`,
  `Attached` and `Added` are final.
- `Status` is a concurrency token, since the drain and the admin actions write it from different
  contexts. When an admin resolved the row after the drain read it, the drain's save fails; it
  reads the row again and retries once, so the admin's status stands.
- `ClientId` is the latest lookup's client only, and `Requests` adds up every client's lookups.
  Each client's own lookups go in `PartnerUnmatchedClients` (keyed on the track and client, with
  that client's `Requests` and first and last seen), saved with the track, for the
  [partner's lookups page](#the-partners-lookups-page). A race between two drains adding the same
  link fails the save like the `TrackKey` race does, as an outage, so the message is retried. The
  migration that added it (`PartnerUnmatchedClients`, 2026-12-21) deleted the existing rows
  rather than backfill them, while the API was only on test.

### The review page

`/PartnerKeys/Unmatched` (`siteAdmin`, linked from the admin index and the clients page): pending
tracks, most requested first, 100 at a time. **Found by title** (`?show=found`) lists the `Found`
rows the same way, as the demand roll-up for songs matched only by title and artist; **All**
(`?show=all`) includes the resolved ones. Each row has the ids, lookups, dates and candidate
songs, and the page shows a count of pending partner pairs on `/SharedIds`.

Each candidate shows its **evidence**: a confidence badge, how its title and artist compare with
the lookup's, and the length difference when the partner sent a length. It's computed on the page
with the API's own `MatchEvidence` against the song as it is now, so it's the evidence the
partner got back unless the song has been edited since. A candidate that now grades as
unrelated (a song retitled since the lookup) is marked as such.

Actions, each returning to the view it was taken from:

- **Attach all same-song matches** (`AttachSameSongs`), above the table when the page has any:
  for up to 100 pending tracks, most requested first, whose candidates include exactly one song
  that is the same song (`MatchEvidence.SameSong`: title and artist `exact` or `normalized`,
  and a length within 15 seconds or none to compare, whatever the ISRC), attaches the partner's ids to it as **attach ids** does. A track
  with two such songs is a duplicate on our side and is left for a person, as is one whose ids
  find no track on the services. Such candidates are marked **same song** on the page.
- **attach ids** on a candidate, or **Attach** to any song id: looks up the partner's Apple Music
  and Spotify ids as service tracks and calls `MusicServiceManager.AttachTracksToSong`, which adds
  their ISRCs and runs the `SharedIdLog.CheckIds` guard, so an id another song holds becomes a
  shared-id candidate rather than a duplicate.
- **Add song** opens the Add Song page (`/Song/Augment?id=…`) with the Apple Music (or Spotify)
  id, so the song is added with its dances through the usual path. **mark added** then finds it by
  the partner's Apple Music and Spotify ids, falling back to the ISRC only when exactly one song
  holds it (compilations and remasters often share one). It refuses when more than one song
  matches, and points to Attach instead.
- **Match checked**, on a `Found` row: the title-and-artist match is the right song. It becomes
  `Checked`, with that song, and reopens if a later lookup misses.
- **Dismiss**: final, for a track that isn't a song we want.
- Every action refuses a track that's no longer open (`Pending` or `Found`), such as a double
  submit or a stale tab after another admin acted, so it never runs twice or overwrites who
  resolved it.
- A track with only an ISRC has no service track to look up, so it can only be added by hand or
  dismissed.

**Access:** `webAppQueueDrainer` in `m4d-api/infra/main.bicep` gives the web app's identity
**Storage Queue Data Message Processor** on the API's storage account. The bicep outputs the queue
endpoint as `unmatchedQueueUri`; set it as `PartnerApi:UnmatchedQueueUri`
(`https://m4dapitest.queue.core.windows.net/`, `https://m4dapiprod.queue.core.windows.net/`) and
restart. Steps are in [add-a-partner](../runbooks/add-a-partner.md) § 0.

### The partner's lookups page

`/PartnerKeys/Lookups?clientId=…` (**Unmatched lookups** on `/PartnerKeys`, **Lookups** on
`/PartnerKeys/Clients`) is a read-only view of one client's rows, for that client's developers
and admins, with the same `CanManage` check as the usage page. It lists the tracks the client
looked up that came back `fuzzy` or `none`, most looked up by that client first, 100 at a time,
with the client's own count and dates, the latest result, and what was done about each, in the
partner's terms:

| Status | Shown as |
| --- | --- |
| `Pending` | In review |
| `Found` | Found by title (send an Apple Music or Spotify id for an exact match) |
| `Checked` | Match confirmed |
| `Attached` | Fixed: lookups with their ids now match exactly |
| `Added` | Added: likewise |
| `Dismissed` | Not added |

**Open** (`Pending` and `Found`, the default), **Resolved** and **All** filter it. The counts
and dates are the client's own; the latest result, candidates and ids are the track's, from its
latest lookup by any client, which is the most useful view and nothing a partner needs kept from
another. Candidates show their evidence, computed on the page as on the review page. The song column links the song a lookup finds now: the
one the ids went to, or for `Found` the title match. It doesn't show who resolved a row or other
clients' lookups, and it doesn't drain the queue, so it runs up to about 20 minutes behind.
`ambiguous` lookups aren't listed.

---

## Capacity and throughput

Planning figures to share with a partner developer. The [measurements](#measurements-2026-10-29)
came in well under the latency estimates.

### Per-request cost

- **Function CPU:** key hash, parsing a ~1 KB request, projecting ~100 `dance_*` fields,
  serializing a few KB of JSON. Low single-digit milliseconds.
- **Search round trip** (same region): an id query measured 9 ms p50 and 14 ms p95; a title and
  artist query 13 ms and 27 ms. A whole request is 10 to 35 ms at the server.

### Per-instance throughput

Flex Consumption limits concurrent HTTP executions per instance by instance size. Since the
function mostly waits on Search, throughput ≈ concurrency ÷ latency. At a conservative 100 ms:

| Instance size | Default HTTP concurrency | At 100 ms | Planning figure (÷2) |
| --- | --- | --- | --- |
| 512 MB (0.25 core) | 4 | ~40 req/s | **~20 req/s** |
| 2,048 MB (1 core) | 16 | ~160 req/s | **~80 req/s** |
| 4,096 MB (2 cores) | 32 | ~320 req/s | ~160 req/s |

**The function will never be the bottleneck; Search will.** That's why the per-client rate limit
is the real control, and the instance cap is only a backstop.

### Expected demand from live recognition

```txt
peak lookups/s ≈ subscribers × fraction active at peak ÷ seconds between lookups × (1 − cache hit rate)
```

With 20% of subscribers active at peak, one lookup per song (~3.5 min = 210 s), and no cache:

| Third-party app subscribers | Peak lookups/s | Share of one 2 GB instance |
| --- | --- | --- |
| 1,000 | ~1 | ~1% |
| 10,000 | ~10 | ~12% |
| 100,000 | ~100 | more than one instance; Search capacity becomes the question |

Two effects push the real numbers lower: **the partner's cache** (dance music repeats heavily, so
a shared cache keyed by ISRC or Apple id absorbs a large share), and **correlated bursts** (at a
dance event, many people recognize the *same* song within seconds, so the cache turns 50 lookups
into one).

### Azure Search capacity (single replica)

Microsoft doesn't publish a queries-per-second figure for any tier. These are rough planning
ranges for **one replica on Basic or S1**:

| Query shape | Rough capacity, one replica | Notes |
| --- | --- | --- |
| Id filter (`ServiceIds/any(...)`, no `search=`, no scoring) | ~50–150 QPS | Filter-only, served from the inverted index |
| Title/artist full text (`searchFields=Title,Artist`) | ~15–40 QPS | Scoring, analyzers, larger result scan |
| **Mixed, planning figure** | **~25–50 QPS** | Assumes the website's own query mix |

Each partner lookup costs **~1.3 Search queries** on average: one id query every time, plus a
full-text query for the ~30% that miss on id. Reserving 20% of a replica for partners gives about
**5 lookups/s** (~300 a minute, ~430,000 a day if sustained). That fits 1,000 subscribers
comfortably; 10,000 fits only if the partner's cache absorbs half or more of the lookups. The 20%
is relative to the website's real load, which averaged ~2.2 QPS, so the actual headroom is larger.

### Settings

| Setting | Value | Why |
| --- | --- | --- |
| Instance size | 2 GB | Faster cold start than 512 MB, which matters with a person waiting |
| Always-ready instances | 0 | Scale to zero until the API brings in income (see [Decisions](#decisions)) |
| Max instances | 2 | One instance covers ~10,000 subscribers; the second covers bursts and instance recycling. Raise to 4 if limits are raised. |
| Per-client rate limit | 20 req/s sustained, burst 50 | ~20× the expected peak at 1,000 subscribers; low enough that a runaway client can't swamp Search |
| Daily cap | 100,000 calls | Far above expected use; catches bugs and loops |
| Soft daily limit | 25,000 calls | Warns, never refuses. Roughly the busy-day figure at 1,000 subscribers, and 4× below the hard cap |

**Room to grow:** before raising limits, look at the search service's own metrics in the portal
(queries per second, latency, throttled query percentage) over the last 30 days. If a partner ever
needs more than the headroom the website leaves, the fix is Search capacity (a second replica or a
higher tier), paid for out of the partnership.

---

## Client expectations

What to put in front of the partner developer, and into the partner terms:

- **Best effort, no SLA.** Same as the website.
- **Cache results** keyed by ISRC or Apple Music id: hits for up to 24 hours, misses for about an
  hour. This is within the bounded caching the terms allow, and it's the biggest lever on both
  latency and load.
- **Timeouts and retries:** time out at ~5 s. Retry once with backoff on `503` or a timeout. Honor
  `Retry-After` on `429`.
- **Degrade gracefully:** if music4dance is unavailable, show the recognition result without dance
  info rather than failing the whole feature.
- **Cold starts:** the first lookup after a quiet period takes about 2.5 s.
- **Fuzzy results are candidates, not answers.** The third-party app decides how to present them,
  using the `evidence` fields. Sending `durationSeconds` makes the evidence much stronger.
- **One track per call.** Library import or other bulk resolution needs a separate conversation
  first.

---

## Failure modes

| Failure | Partner API |
| --- | --- |
| Web app down, restarting, deploying | **Up.** Keys can't be issued or revoked; the unmatched queue waits. |
| SQL down or degraded | **Up** |
| Web app overloaded by crawlers or an attack | **Up**; partner traffic doesn't compete for web app threads either |
| Azure Search down | Down (503 with `Retry-After`) |
| Search throttling when the website overloads the shared replica | 503s in those minutes |
| Function Storage account down | Up; usage counts and unmatched tracks stay in memory for a later flush |
| Partner-keys vault down | Up on cached keys; new keys and revocations wait. An instance that starts during the outage returns 503. |

The remaining single point of failure is **Azure Search**, which is acceptable under best effort.
In the 30 days before the spike it throttled in 34 minutes, almost all during one site overload.
A single-replica search service is also briefly unavailable during Microsoft's own maintenance;
the partner's retry and cache behavior covers that. A second replica would improve availability
for both the partner and the website, but that's a business decision, not a prerequisite.

---

## Operations

- **Infrastructure as code.** `m4d-api/infra/main.bicep` with `test.bicepparam` and
  `prod.bicepparam`: Flex plan, function app, Storage account (identity access only, no account
  keys), partner-keys vault, Application Insights with its Log Analytics workspace, alerts, and
  role assignments (Storage data roles on its own account, Secrets User on the vault for the
  function, Secrets Officer, the queue processor and the table reader for the matching web app).
  `m4d-api/infra/deploy.ps1 -Environment test|prod` creates the resource group, deploys the
  template, grants the index role, and deploys the code. One resource group per environment, named
  like the function app.
- **Environments.** `m4d-api-test` → alias `songs-api-test`, key writer web app `m4d-test`;
  `m4d-api` → `songs-api-prod`, key writer `msc4dnc`. In test, the person deploying also gets
  Secrets Officer, for adding keys by hand with `new-key.ps1`. Give a partner developer a test key
  first.
- **Deployment.** Infrastructure changes create role assignments, so they run by hand from
  `deploy.ps1` under an Owner account; they're rare. Code deploys need only rights to deploy to the
  function app: `deploy.ps1 -SkipInfrastructure`. A separate pipeline is proposed in
  [partner-api-deploy-pipeline](../plans/partner-api-deploy-pipeline.md), so API deploys and web
  app deploys stay independent. The web app's deploy workflows target the web apps only.
- **Custom domain.** `api.music4dance.net` with a Flex site-scoped managed certificate. DNS points
  straight at the function, not through the web app or an edge proxy. A versioned path (`/v1`) is
  the contract.
  - The zone's DNS is at Cloudflare (see [cloudflare-migration](../plans/cloudflare-migration.md));
    any record added at Namecheap is ignored. The records are a CNAME `api` to the function app's
    default hostname and a TXT `asuid.api` with the function app's domain verification ID
    (`properties.customDomainVerificationId` on the site), which differs from the web app's. Keep
    the TXT record, because certificate renewal checks it again.
  - Set up 2026-11-19. With both records resolving:
    1. `az webapp config hostname add -g m4d-api --webapp-name m4d-api --hostname api.music4dance.net`
    2. `az webapp config ssl create -g m4d-api -n m4d-api --hostname api.music4dance.net` issues the
       free managed certificate in a minute or two. The CLI prints a harmless deserialization
       traceback. On Flex the certificate is **site-scoped**
       (`Microsoft.Web/sites/m4d-api/certificates`), so `az webapp config ssl show`, `list` and
       `bind` never find it. Read it with
       `az rest --method get --url .../sites/m4d-api/certificates?api-version=2024-11-01`.
    3. Bind it with a PUT to `.../sites/m4d-api/hostNameBindings/api.music4dance.net` with
       `sslState: SniEnabled` and the certificate's `thumbprint`.
    4. Check `https://api.music4dance.net/v1/health`. For the first few minutes Windows `curl` may
       fail its revocation check on the new certificate. Retry, or use `--ssl-no-revoke`.
  - Keep `api` **DNS only** (grey cloud), never proxied. A proxied name resolves to Cloudflare, so
    the managed certificate couldn't be issued or renewed. Bot Fight Mode can't be skipped per host
    and could challenge server-to-server calls. And the API stays independent of Cloudflare's
    edge.
  - The rate limit and daily cap are per API key, not per IP, so they don't need the web app's
    `CF-Connecting-IP` handling. That would change only if `api` were ever proxied.
- **Monitoring.** Application Insights on the function. `Program.cs` removes the SDK's default
  Warning-and-above filter, so the per-request `Resolved {Match} by {Method} for {Client}` lines
  with their Search timings are kept.
  - **Limit alerts:** the `alerts` list in `m4d-api/infra/main.bicep`, two log alerts on the
    Application Insights `traces` (`m4d-api-soft-limit`, severity 3, and `m4d-api-daily-cap`,
    severity 2), checked every 15 minutes, split by the client id in the message, emailing the
    `m4d-admins` action group. Each fires once per episode and doesn't auto-resolve, since the
    warning is an event, not a state. The rate limit logs `Client {Client} hit its rate limit` at
    most once a minute per instance; that's worth a query rather than an alert. Only production
    sets `alertActionGroupName`; test creates no alerts.
  - **Health alerts,** on `Resolve` requests only, so the deploy script's cold `/v1/health` checks
    don't count. `m4d-api-server-errors` (severity 1, every 5 minutes over 15) fires when at least
    3 lookups, and 5% or more of them, return 5xx. `m4d-api-slow-lookups` (severity 2, every 15
    minutes over 30) fires when p95 is over 1 second across at least 50 lookups. Normal p95 is
    under 100 ms, and a cold start is 2–3 s, so the minimum counts keep one failure or one cold
    start from firing either. Both resolve themselves and email when they do.
  - **Warnings aren't sampled.** The worker's Application Insights SDK samples adaptively at 5
    items a second by default, which under load would drop most of these once-a-day warnings.
    `Program.cs` turns the default off and adds `SampleBelowWarnings`, which samples the same way
    but always keeps warnings, errors and exceptions.
  - **No availability test.** Standard tests are billed per run (5-minute probes from two regions
    are ~17,000 runs a month), and probes would keep waking the function and undo scale-to-zero.
    Partner traffic and the 5xx alert show an outage instead.
- **Build hygiene.** `m4d-api` and `m4d-api.Tests` are in `music4dance.sln`, so the warning-clean
  `-warnaserror` CI build covers them.

---

## Decisions

| Question | Decision |
| --- | --- |
| Service level | Best effort, no SLA, same as the website. Search replicas aren't a prerequisite. |
| Usage pattern | Live recognition, one track per call. Library import is a separate discussion. |
| Subscriber ids | Not sent. Settlement uses call volume or the partner's reporting. |
| Fuzzy matches | Returned as candidates with evidence (including length); the third-party app decides how to present them. Hits that only share a word with the track are left out (2026-12-20). |
| Client authentication | API keys, issued by the partner developer from a music4dance.net page, hashes in a dedicated Key Vault per environment. |
| Cold starts (2026-11-19) | **No always-ready instance until the partner API brings in income.** Production scales to zero and accepts the ~2.5 s first lookup after a quiet spell. `alwaysReadyHttpInstances` in `m4d-api/infra/prod.bicepparam` is pinned to 0, and raising it is a deliberate cost decision. |
| Availability tests (2026-11-19) | **Deferred indefinitely.** See [Operations](#operations). |
| Hard and soft limits (2026-11-23) | Hard limits protect Search and answer `429`; the soft limit only warns, as the cue to talk to the partner. |

## Open questions

1. **Duration.** The first partner (`danzq`) started sending `durationSeconds` after 2026-12-20,
   so length is now evidence on their lookups. Whether they'd rather also compare each
   candidate's `lengthSeconds` with their own tolerance is still open.
2. **Fuzzy thresholds.** The ±15 s length tolerance and the text-match rules are starting
   values. Tune them against real recognitions now that durations arrive.
3. **Tempo as evidence.** If the partner can send the track's tempo, a candidate within a few
   percent of ours could count as the same song even with a `partial` title, a different artist
   or a length outside the tolerance (live versions, covers, extended mixes). A grouping of
   recordings under one composition is a larger option.
4. **Accepted-candidate feedback.** Would the partner report which fuzzy candidate a user accepted?
   That's the best signal for attaching ids to songs, but it's a write path, however narrow, and
   needs the same care as the voting API.
5. **Starting limits.** The spike showed 20 req/s is absorbed easily on a normal day, but a strict
   20% carve-out of one replica argues for ~5 req/s. The client secret can set either per partner.
6. **Startup warming.** Fetching a token and running one Search query at startup would cut about
   0.5 s from a cold start. It depends on how the partner app handles a 2.5 s first lookup.

## Future improvements

- **Longer-period usage:** a range selector with a monthly rollup, and CSV download, first; see
  [partner-api-usage-history](../plans/partner-api-usage-history.md).
- **Title-only `none` rows** sit in `Pending` with only Dismiss. They'd fit better beside `Found`,
  as demand.
- **A `Partner API` source filter on `/SharedIds`.** The unmatched page shows the pending count
  instead.

---

## Design background: the standalone host vs the in-app API

[public-api-authorization](../plans/public-api-authorization.md) designed the public API inside
the web app, with OpenIddict tokens and per-user OAuth. Its PR 1 (the OpenIddict foundation,
behind a disabled flag) is merged, and stays as the base for a later **account linking** phase,
where third-party app users connect an m4d account so their votes count; that phase genuinely
needs the web app. Its PRs 2–4 (the subscriber MVP as a `/v1` controller in `m4d`) were replaced
by this API. Its security checklist still applies: bearer only, no secrets in query strings,
per-client limits, no unbounded result sets, and no list-all endpoint.

### Goals and non-goals

#### Goals

- Partner lookups keep working when `msc4dnc` (the production App Service) is down, restarting,
  or being redeployed.
- Keep the web app's attack surface and load separate from partner traffic, in both directions.
- Near-zero fixed cost at MVP volume.
- Record what settlement and fair use need, per-client call counts by day and match method, plus
  unmatched identifiers, without writing to SQL.

#### Non-goals

- An SLA of any kind.
- Surviving an **Azure Search** outage. Search is the data.
- Per-subscriber identifiers. The partner won't send them.
- Library import or other bulk resolution.
- Per-user accounts, `/v1/me`, voting, or anything that reads `ApplicationUser`. Those need the web
  app and stay in the OpenIddict design.
- A general search API. This covers resolution only.

### What the API depends on, in the app and standalone

| Need | In-app design | Standalone, as built | App-independent? |
| --- | --- | --- | --- |
| Song lookup by ISRC / Apple / Spotify id | `SongIndex.Search` with `ServiceIds/any(id: search.in(...))`, as in [SongController.cs:229](../../m4d/Controllers/SongController.cs#L229) | The same OData filter, sent from the function | Yes |
| Fuzzy title + artist | `SongIndex.SongsFromTitleArtist`, [SongIndex.cs:1339](../../m4dModels/SongIndex.cs#L1339) | The same query (`searchFields=Title,Artist`), with `MatchEvidence` | Yes |
| Song fields in the response | `CreateSongs` decompresses `Properties` and replays the property log into `Song` | The denormalized index fields, read directly | Yes |
| Dance names | `Dances.Instance`, loaded by `DanceStatsManager` via `FileManager` | `dances.json` bundled into the function, loaded with `DanceLib` | Yes |
| Index name | `SEARCHINDEX` / `SEARCHINDEXVERSION` + `appsettings.json` sections | A Search index alias | Yes |
| Client authentication | OpenIddict bearer (per-user tokens) | API keys, hashes in a Key Vault | Yes |
| Metering / global cap | `RateLimitingMiddleware` (per IP, in memory) | In-function limiter + Table Storage counters | Yes |
| Usage attribution | `UsageLog` in SQL | Table Storage aggregates | Yes |
| Unmatched-id review | A SQL table | A Storage queue, drained by the web app when it's up | Yes |

### Failure modes compared

| Failure | In-app design | Standalone |
| --- | --- | --- |
| Web app down, restarting, deploying | API down | **API up** |
| SQL down or degraded | API down (entitlement check, `UsageLog`) | **API up** |
| Web app overloaded by crawlers or an attack | API slow or down | **API up** |
| Azure Search down | API down | API down |
| OpenIddict token endpoint down (web app down past the token lifetime) | API down | n/a |

### Hosting options considered

| Option | Fixed cost | Independence from app | Fit | Verdict |
| --- | --- | --- | --- | --- |
| **A. Azure Functions, Flex Consumption** (.NET 10 isolated) | ~$0 on demand; optional always-ready instance | Full: own plan, own identity, own hostname | C# and `DanceLib` reuse, managed identity to Search, scale to zero | **Chosen** |
| B. Azure Container Apps (consumption) | ~$0, scale to zero | Full | Same code as a minimal ASP.NET Core API in a container. More moving parts (registry, image builds). | Fallback if Functions chafes |
| C. APIM Consumption, policy-only proxy to Search | ~$0 + per call | Full | No code, but response shaping in policy XML is awkward. Consumption **lacks `rate-limit-by-key` and `quota-by-key`** (they need Basic v2+ at a real monthly cost). | No: wrong tool at this scale |
| D. Give the partner a Search **query key** | $0 | Full | Zero compute, but their app couples to our Azure schema and OData; no metering, no response shaping; a full-index key exposes `Properties`/`Users`/`Comments`. | No: no contract, no control |
| E. Second App Service / slot running m4d | Plan cost | Partial: same code, same failure modes | Shields against platform problems but not app bugs or SQL outages | No |
| F. Keep it in the web app | $0 | None | Simplest | The baseline |

**Why Flex Consumption** (checked 2026-09-29): it's Microsoft's recommended serverless plan (the
older Linux Consumption plan gets no new features); it supports .NET 10 in the isolated worker
model; on-demand billing has a monthly free grant, so MVP volumes cost close to nothing. Cold
starts are the tradeoff, and an always-ready instance removes them for a small fixed charge. Its
limits (one app per plan, no deployment slots, 30-second host start timeout) don't bite here.

### Authentication: why not the web app's tokens

OpenIddict `client_credentials` is the obvious choice for a server-to-server client, and it works
when the API lives in the web app. **For a standalone host it defeats the purpose:** the token
endpoint is `/connect/token` on music4dance.net. With one-hour access tokens, a web app outage
longer than an hour (or any outage that hits a token refresh) takes the API down anyway.

| | **API key** (chosen) | **Entra ID client credentials** |
| --- | --- | --- |
| What the partner holds | A random 256-bit key, e.g. `m4d_live_…` | A client secret or certificate for an app registration in our tenant |
| Validation | The function hashes the presented key (SHA-256) and compares against stored hashes in constant time | The function validates Entra JWTs: issuer, audience, `roles` claim `Songs.Read` |
| Issuer availability | No issuer | Microsoft's identity platform (independent of m4d) |
| Rotation | Two active keys per client; add new, partner switches, delete old | Standard secret or certificate rollover |
| Revocation | Disable the key's vault secret; takes effect within the 5-minute refresh | Disable the app registration or remove the role assignment |
| Build cost | ~50 lines | Configuration, plus the partner adopts MSAL or an equivalent library |

Entra stays available if a later partner prefers it.

### Measurements (2026-10-29)

A spike (resolve and health, the platform's function keys standing in for API keys) ran in West US
next to Search, with **Search Index Data Reader scoped to the `songs-test-3` index only**, queried
through the alias `songs-api-test`. Index-scoped roles work through an alias.

**Warm latency**, 300 sequential requests over 300 confirmed songs from the test index:

| | Server p50 / p95 | Estimate before the spike |
| --- | --- | --- |
| Id search query | 9 / 14 ms | 20–60 ms |
| Title/artist search query | 13 / 27 ms | 50–150 ms |
| Whole request, id hit | 10 / 15 ms | ~100 ms blended |
| Whole request, id miss then title/artist | 21 / 35 ms | |

From a home connection the client saw ~130 ms, almost all network round trip and TLS. Id lookups
resolved 200 of 200; title + artist put the expected song first in 98 of 100 and rated 98 of them
`high`. The test environment matched those numbers on 2026-11-01.

**Cold starts.** Probes after idle gaps of 5 to 30 minutes all landed on a new instance, so Flex
scales to zero in under 5 minutes. A cold request took **2.2–2.5 s** against ~180 ms warm. About
0.5–0.65 s of that is the first Search call (managed-identity token plus connection setup).

**Load**, at an ordinary hour (site Search load ~1.2 QPS), 70% id lookups and 30% id miss then
title/artist:

| Step | Requests | Errors | Server p50 / p95 / max | Search p95 | Search QPS added |
| --- | --- | --- | --- | --- | --- |
| 5 req/s × 2 min | 601 | 0 | 10 / 37 / 93 ms | 23 ms | ~7 |
| 10 req/s × 2 min | 1,201 | 0 | 8 / 24 / 113 ms | 14 ms | ~14 |
| 20 req/s × 2 min | 2,401 | 0 | 8 / 22 / 203 ms | 14 ms | ~27 |

No throttling at any step, and one 2 GB instance served all of it. The test stopped at 20 req/s
rather than look for the replica's ceiling, because test and production indexes share the one
replica.

**Site overload on the shared replica.** From per-minute metrics for 2026-09-29 to 2026-10-28,
the `music4dance` service (Basic, 1 replica, 1 partition) averaged ~2.2 QPS and throttled in
**34 of 43,200 minutes** (an estimated ~4,100 queries, 0.1%), 23 of them during one site overload
on Oct 24–25. So partner availability is tied mainly to site overload events, and throttling site
traffic protects both. Read the throttling metric at 1-minute grain: an hourly Maximum makes a
single bad minute look like a bad hour.

**Found along the way:** some ISRCs are stored lowercase in `ServiceIds` and `search.in` is
case-sensitive, so the resolver queries both cases (normalizing to uppercase when the index is
written would be the proper fix); and the index's `Tempo` is beats per minute, not measures per
minute.

---

## History

- #370 (2026-11-02): the plan for a standalone host; the spike (2026-10-29) before it.
- #372 (2026-11-02): the `m4d-api` Functions skeleton, Bicep, `/v1/health`, the test environment.
- #374 (2026-11-04): the resolve endpoint, with evidence for fuzzy candidates and the index
  contract test.
- #389, #391 (2026-11-05): API keys validated in the function with per-client limits and the usage
  table; key issuing pages in the web app.
- #392 (2026-11-07): DNS moved to Cloudflare; `api` stays DNS only.
- #418 (2026-11-20): production (`api.music4dance.net`), scale to zero, availability tests deferred.
- #428, #430 (2026-11-23 to 24): the soft daily limit, split limit counts, the 30-day usage page.
- #452 (2026-11-30): the unmatched queue, its drain and review page, and the limit alerts.
- #454 (2026-11-30): 5xx and latency alerts, and the alias repoint step.
- #475 (2026-12-06): the `Found` status for fuzzy rows with nothing to attach.
- 2026-12-20: unrelated title hits left out of fuzzy results; candidate evidence on the review
  page; this doc moved from `plans/partner-api-standalone-host.md` and rewritten as a reference.
- 2026-12-21: per-client lookups (`PartnerUnmatchedClients`) and the partner's read-only lookups
  page; the length bands (5 s high, over 15 s low) replaced by one 15-second tolerance between
  `high` and `medium`; **Attach all same-song matches** on the review page.

## Related

- [add-a-partner](../runbooks/add-a-partner.md): adding a client, issuing, rotating and revoking
  keys
- [public-api-authorization](../plans/public-api-authorization.md): the in-app OAuth design and
  security checklist
- [partner-api-deploy-pipeline](../plans/partner-api-deploy-pipeline.md): routine code deploys
  through GitHub Actions (proposed)
- [partner-api-usage-history](../plans/partner-api-usage-history.md): longer-period usage
  (proposed)
- [shared-id-review](../songs/shared-id-review.md): the pair queue and review page `ambiguous`
  results go to
- [search-index-versioning](../search/search-index-versioning.md): the cutover the alias step
  joins
- [song-search-service](../search/song-search-service.md): the in-app search layer this bypasses
- [hosting-and-identity](hosting-and-identity.md): the managed-identity RBAC pattern
- [Azure Functions Flex Consumption plan](https://learn.microsoft.com/azure/azure-functions/flex-consumption-plan)
- [Azure AI Search index aliases](https://learn.microsoft.com/azure/search/search-how-to-alias)
