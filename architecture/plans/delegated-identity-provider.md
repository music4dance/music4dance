# Delegated Identity: Moving Sign-In to a Hosted Identity Provider

**Type:** Plan
**Status:** Proposed
**Last verified:** 2026-12-11 (code read; vendor pricing and features checked against public pages the same day, see [Sources](#sources))
**Code:** `m4d/Configuration/M4dApplicationExtensions.cs` (`AddDefaultIdentity`, cookie, `PasswordHasherOptions`), `m4d/Configuration/AuthenticationBuilderExtensions.cs` (Google, Facebook, Spotify), `m4d/Areas/Identity/` (31 page models), `m4d/Areas/Identity/M4dSignInManager.cs`, `m4dModels/ApplicationUser.cs`, `m4d/Utilities/AdmAuthentication.cs` (Spotify user tokens), `m4d/Middleware/RateLimitingMiddleware.cs`, `m4d/PublicApi/` (OpenIddict foundation)

**Context:** music4dance stores password hashes in `AspNetUsers` and runs every credential
flow itself: registration, email confirmation, password reset, lockout, TOTP 2FA, and the
login-page bot defenses. The [public API plan](public-api-authorization.md#identity-provider-strategy)
deferred the question of handing that to a hosted service. With the
[partner API](partner-api-standalone-host.md) shipped and the per-user OAuth work no longer
urgent, this plan takes it up: what we can delegate, what has to stay, what it costs in money
and effort, how sign-in changes for users, and how it fits with letting third-party apps act for
a user.

**Goals**

- No password hashes in our database. Ideally no passwords at all for most users.
- Not dependent only on Google and Facebook. Users who don't want a social account need a
  first-class way in.
- Keep `ApplicationUser`: usernames, roles, subscriptions, preferences, and the attribution
  of every vote and edit in the song history.
- Prefer Azure, but compare honestly.
- Leave a clean path to per-user authorization for third-party apps (the DanzQ-style flow).

**Short answer:** Yes. The local user table stays as the profile and authorization record,
and a hosted provider takes over credentials. ASP.NET Core Identity already has the right
seam: **external logins**. The hosted provider becomes one more external login, "music4dance
account", next to Google and Facebook. `ApplicationUser`, roles, the sign-in cookie, and the
`AspNetUserLogins` link table all stay. The password, lockout, reset, and 2FA columns and pages
go unused and are removed later.

The recommendation is **Microsoft Entra External ID** with **email one-time codes and passkeys**
as the main ways in, plus Google, Facebook and Apple. We **don't migrate password hashes**:
existing users confirm their email once with a code and are linked to their existing account.
For third-party apps, **keep OpenIddict as our own authorization server** and let it sign users
in through the new provider. That way client registration, consent, scopes and revocation
stay ours. Monetary cost is $0 under 50,000 monthly active users, or about $35 a month or more
if sign-in should appear on `login.music4dance.net` instead of a Microsoft domain. The
implementation is about three weeks of work over five PRs. Phase 0 is worth doing whatever
provider is chosen.

---

## What "auth" covers today, and what can move

| Piece | Where it lives | Can it move to the provider? |
| --- | --- | --- |
| Password hashes (`PasswordHasherCompatibilityMode.IdentityV2`) | `AspNetUsers.PasswordHash` | **Yes.** This is the point of the plan |
| Registration form, email confirmation, resend | `Register`, `ConfirmEmail`, `ResendEmailConfirmation` pages, email through ACS | **Yes.** The provider verifies email ownership |
| Forgot and reset password | `ForgotPassword`, `ResetPassword` | **Yes**, or it disappears with passwordless sign-in |
| Lockout (3 tries, 15 minutes) | Identity options | **Yes** |
| TOTP 2FA and recovery codes | 9 pages under `Manage/` | **Yes.** Most providers also offer passkeys |
| Google and Facebook sign-in | `AddGoogle`, `AddFacebook` in `AuthenticationBuilderExtensions` | **Yes.** They're federated at the provider, which also adds Apple |
| **Spotify sign-in** | `AddSpotify`, with `SaveTokens` and `playlist-modify-public` | **No, and that's a problem.** See [Spotify](#spotify-sign-in-is-really-api-authorization) |
| Login-page abuse defense (rate limits, random delay, CAPTCHA escalation, `AuthenticationTracker`) | `RateLimitingMiddleware` on `/identity/*`, [bot-and-abuse-defense](../security/bot-and-abuse-defense.md) layer 2 | **Mostly yes.** The provider's sign-in page takes the credential-stuffing traffic. The username-picker page stays ours |
| Usernames, and their validator that blocks `: ; , \| @` | `ApplicationUser.UserName`, `UsernameValidator` | **No.** Usernames are written into the song property log (`User=dwgray`) and can't move |
| Roles (`siteAdmin`, `canEdit`, `premium`, `partnerDeveloper`, …) | `AspNetUserRoles` | **No.** They drive authorization everywhere, and the provider has no need to know them |
| Subscription, privacy, contact and display preferences, `HitCount`, … | `ApplicationUser` columns | **No** |
| Foreign keys from `Searches`, `ActivityLog`, `UsageLog`, offer claims | SQL | **No.** They key on `ApplicationUser.Id`, which doesn't change |
| Sign-in cookie, security stamp, and role refresh | Identity's application cookie | **Stays.** We still issue our own session after the provider says who the user is |
| OAuth server for third-party apps | OpenIddict foundation (`m4d/PublicApi/`) | **Optional.** See [Third-party apps](#how-this-fits-third-party-apps-and-the-openiddict-plan) |

So it's the credential layer that moves, not the user model. Three things make that easier
than it sounds:

1. **The external-login path already exists and already does the hard part.** `ExternalLogin`
   finds an existing `AspNetUserLogins` row, or, for a new identity, asks the user to choose a
   username and creates the `ApplicationUser`. A hosted provider is one more scheme in that
   flow.
2. **`ApplicationUser.Id` doesn't change.** The provider's user id is stored as the
   `ProviderKey` of a login row. Nothing that references users needs to change.
3. **`ApplicationUser` can keep inheriting from `IdentityUser`.** The password, lockout and
   2FA columns go unused (and `PasswordHash` gets nulled). Removing the inheritance would touch
   EF mappings, `UserManager` use across the app, and the backup format, and gains nothing. It
   isn't part of this plan.

---

## Target architecture

```txt
 Browser
   │  1. GET /Identity/Account/Login  (or any [Authorize] page)
   ▼
 music4dance.net (m4d, ASP.NET Core)
   │  2. Challenge "m4d-id" (OpenID Connect, code flow + PKCE)
   ▼
 Identity provider  (login.music4dance.net → Entra External ID tenant)
   • email one-time code, passkey, optional password (held by the provider)
   • Google / Facebook / Apple federated here
   • its own SSO session cookie, MFA, lockout, bot protection
   │  3. id_token (sub, email, email_verified)
   ▼
 m4d /signin-m4d-id
   │  4. Identity external-login flow:
   │     AspNetUserLogins (m4d-id, sub) → ApplicationUser
   │       • found          → sign in
   │       • not found, verified email matches a confirmed user → link once, sign in
   │       • not found      → choose a username (existing ExternalLogin page) → create
   │  5. Issue the music4dance cookie (roles, security stamp, as today)
   ▼
 Site as today. Roles, subscription and premium checks are unchanged.
```

The provider answers "who is this person, and did they prove it?" music4dance answers
everything after that: which username they have, what they may do, what they've paid for.

**Provider id is the key, not email.** The link row holds the provider's immutable subject id.
Email is copied into `ApplicationUser.Email` at each sign-in, so mail still goes to the right
place, but it's never the join key after the first link.

**Sign-out** clears our cookie and calls the provider's end-session endpoint. Otherwise the
next sign-in is silent and "sign out" looks broken on a shared computer.

---

## Provider options

All prices are list prices checked 2026-12-11 and in US dollars. Where a vendor page didn't
show a number, it's marked *verify*. Vendor pricing for this category has changed often (Auth0
in 2023 and 2024, Clerk in February 2026), so recheck before committing.

### Summary

| Option | Monthly cost at our scale | Custom sign-in domain | Password-hash import | Native Azure fit | Verdict |
| --- | --- | --- | --- | --- | --- |
| **A. Entra External ID** | $0 under 50,000 MAU. About $35+ for a custom domain (Azure Front Door Standard base fee, *verify*) | Yes, through Azure Front Door | No. Just-in-time migration through a REST extension instead | Best: same billing, managed identity, Graph | **Recommended** |
| B. Auth0 (Okta) | $0 under 25,000 MAU (free plan). Paid B2C starts at $35/month for 500 MAU and climbs steeply | Yes, 1 included free | **Yes**: bulk import of PBKDF2 hashes, or lazy migration with a login script | Neutral: SaaS, OIDC | Strong runner-up; best sign-in UX and migration; pricing risk |
| C. Logto Cloud (or self-hosted) | $0 under 50,000 MAU on cloud; self-host costs hosting plus a database | Yes | Yes (import with hashes) | Neutral; self-host could run on Container Apps | Plausible if Microsoft's sign-in UX is unacceptable and Auth0's pricing is a worry |
| D. Clerk | $0 under 50,000 retained users; Pro $25/month | Yes | Yes | Weak: React and Next.js first, thin .NET support | Not a fit for a Razor and Vue MPA |
| E. Keycloak or Zitadel, self-hosted | Hosting (roughly $30–80/month for a container plus a database), plus our time | Yes | Yes | Self-run | No: we'd be running an identity server, which is the job we want to hand off |
| F. Google Identity Platform / Firebase Auth, AWS Cognito | Free tiers (Google ~50,000 MAU; Cognito smaller), *verify* | Yes | Yes (Firebase imports several hash formats) | Off-Azure | Workable, but no advantage over A or B for us |
| G. **Stay on ASP.NET Identity, go passwordless** | $0 | n/a (our own pages) | n/a | Already here | **Plausible alternative**, see [below](#option-g-stay-in-house-and-remove-passwords-instead) |
| Azure AD B2C | n/a | | | | **Not available**: closed to new customers since 2025-05-01; External ID is its successor |

"MAU" is the count of distinct users who **sign in at the provider** in a calendar month. A
user who stays signed in on our cookie doesn't sign in at the provider at all. Our cookie is a
1-day sliding session, so a regular visitor goes through the provider's SSO session (silently)
about once per visit day. They still count once per month at most.

### Our MAU

We don't have an exact number yet. `ApplicationUser.LastActive` is set at sign-in and on
activity, so an upper bound for a month is:

```sql
SELECT COUNT(*) FROM AspNetUsers
WHERE LastActive >= '2026-11-01' AND LastActive < '2026-12-01'
  AND Email NOT LIKE '%@music4dance.net' AND Email NOT LIKE '%@spotify.com'  -- pseudo users never sign in
```

Run it for the last few months before deciding. Every indication is that it's far below
25,000, so every hosted option above is free for us at list price, and the decision turns on
fit, user experience and risk, not the monthly bill. The one exception is the custom
sign-in domain on Entra.

### A. Microsoft Entra External ID (recommended)

Microsoft's customer-identity service and the successor to Azure AD B2C. An *external tenant*
holds our users; our web app is an app registration in it.

**What we'd use** (from the external-tenant feature matrix, updated 2026-11-18):

- **Sign-in methods:** email + password, email one-time passcode, and passkeys (FIDO2) on the
  Microsoft-hosted pages. Sign-in with a username or alias is in **preview**. Phone number as a
  first factor isn't supported.
- **Federation:** Google, Facebook, Apple, Microsoft accounts, any OpenID Connect provider, and
  SAML/WS-Fed. Generic OAuth 2.0 (which Spotify is) isn't on the list.
- **MFA:** email code, SMS (paid add-on), TOTP, passkey.
- **Custom URL domain** (`login.music4dance.net`): optional for hosted sign-in. It must be a
  subdomain, not the apex, and the token issuer stays on `<tenant>.ciamlogin.com`. See
  [Custom URL domain: is Front Door required?](#custom-url-domain-is-front-door-required)
- **Branding:** company branding (logo, colors, background, some text and CSS) on the hosted
  pages. It's not our own HTML.
- **Custom authentication extensions:** REST callouts at sign-up and sign-in events, including
  `OnPasswordSubmit` for just-in-time password migration and attribute collection at sign-up.
- **App registrations** are single-tenant. Users can consent to an app's delegated permissions
  on our own APIs ("My APIs"), but not to anything that needs admin consent.

**Costs**

| Item | Cost |
| --- | --- |
| Up to 50,000 MAU | **$0** |
| Above 50,000 MAU | Per-MAU rate; the pricing page showed a placeholder on 2026-12-11, so confirm in the [pricing calculator](https://azure.microsoft.com/pricing/calculator/?service=microsoft-entra-external-id). Irrelevant at our scale |
| SMS MFA | Per verification attempt, by country tier. We wouldn't enable it |
| Custom domain | Azure Front Door Standard: a monthly base fee (about $35 as last published, *verify*) plus small per-request and data charges. `login` would be a DNS-only Cloudflare record to Front Door, as `api` is to the function. See below on whether Cloudflare alone could do it |
| Email | The provider sends the verification and one-time-code mail itself, from a Microsoft sender. A custom email provider is possible through an extension |

#### Custom URL domain: is Front Door required?

Reread 2026-12-11. **The current docs don't say Front Door is required, but it's the only
supported setup they document.**

- The concept page (updated 2026-11-18) is written generically: "a reverse proxy service, such
  as Azure Front Door, can use the custom URL domain to direct sign-ins to your application",
  and "You can use Azure Front Door, which is a separate Azure service that incurs extra
  charges." Nothing on the three pages says "must" or "only" about Front Door.
- But every step of the how-to (updated 2026-02-06) is Front Door, and nothing describes
  another proxy: no required headers, no origin settings. The how-to sets the origin host header
  to `<tenant>.ciamlogin.com`, so Entra must learn the original domain some other way, and the
  docs don't say how. It may depend on something only Front Door sends.
- The GA announcement (2024-12-02) was explicit: "With this release, you must configure Azure
  Front Door as a reverse proxy."
- Microsoft's [Cloudflare integration tutorial](https://learn.microsoft.com/en-us/entra/external-id/customers/tutorial-configure-cloudflare-integration)
  puts Cloudflare's WAF **in front of** Front Door, not instead of it. The same holds for
  Akamai.

So the docs have loosened their wording, but they don't document a Front Door-free setup, and
Microsoft's own Cloudflare path still includes Front Door. A Cloudflare-only proxy (a proxied
`login` record with an origin override to `ciamlogin.com`) could be tried in an afternoon on the
Phase 1 trial tenant. If Entra rejects it, the errors to expect are `RoutingFromInvalidHost`
(399265) or `InvalidCustomUrlDomain` (399280). Even if it works, it's unsupported and could break
without notice, so it's an experiment, not a plan. Ask Microsoft support before relying on it.

**Strengths for us**

- It's free at our scale, and it's in the Azure subscription we already pay for and monitor.
- It supports passkeys and email codes natively, so most users need no password at all.
- Apple sign-in comes for free, which matters if an iOS app ever signs users in.
- Microsoft's sign-in infrastructure absorbs credential stuffing and the distributed login
  attacks that [bot-and-abuse-defense](../security/bot-and-abuse-defense.md) layer 2 was built
  for (the 2026-03-05 incident).
- Admin accounts can be required to use passkeys, which is the strongest protection we could give
  `siteAdmin`.

**Weaknesses**

- **The sign-in page is Microsoft's, not ours.** Branding helps, but it looks like an Entra
  page. Without the custom domain, the address bar shows `music4dance.ciamlogin.com`, which
  is legitimate but unfamiliar.
- **No end-user account portal.** Changing an email address or managing passkeys outside the
  sign-in flow has to be built by us, through Microsoft Graph. (Password reset is on the
  sign-in page.)
- **Product churn.** B2C to External ID was a forced migration for B2C customers. That's a
  risk with any vendor, but Microsoft has a record of renaming and replacing here.
- Activity logs in the tenant are short (7 days on the free tier, per the feature page;
  *verify*), so sign-in history we want to keep has to come from our own logs.

### B. Auth0 (runner-up)

The most polished customer-identity product. Universal Login is a hosted page we can theme
heavily; the free plan includes a custom domain.

- **Free plan:** up to 25,000 MAU, 1 custom domain, community support only, and 1 day of log
  retention. Paid B2C plans start at $35/month for 500 MAU and rise to about $1,400/month at
  20,000 MAU (third-party summaries of the B2C pricing tab, *verify*). If the free plan ever
  stopped covering us, the jump would be steep.
- **Migration is the best of any option.** Auth0 can bulk-import ASP.NET Identity PBKDF2
  hashes (`custom_password_hash`, after stripping Identity's version byte), so existing users
  keep their password with no visible change and no extension of ours stays in the sign-in
  path. Or it can migrate lazily with a login script that checks the old hash.
- **Third-party apps:** Auth0 supports third-party applications, user consent and dynamic
  client registration natively. It could replace OpenIddict, not just sit behind it.
- **Against it:** it isn't Azure, so it's another vendor, bill and console. Okta has changed
  Auth0's free and paid tiers before, and its pricing above the free plan is the steepest here.

Choose Auth0 over Entra if **keeping every user's existing password with zero friction**, or a
**fully branded sign-in page at $0**, matters more than staying in Azure.

### Option G: stay in house and remove passwords instead

Not a delegation, but it answers the first goal directly, so it belongs in the comparison.

.NET 10 added **passkeys to ASP.NET Core Identity** (`AspNetUserPasskeys`, a migration and a
few pages). Add **email sign-in links or codes** (Identity's token providers already generate
them), and a user can have an account with no password. Over time:

1. Offer passkey enrollment after sign-in, and email-code sign-in as the alternative.
2. When a user enrolls a passkey, null their `PasswordHash`.
3. Later, stop accepting passwords entirely and null the rest.

| | Delegated (A or B) | In house (G) |
| --- | --- | --- |
| Password hashes held | None | None, eventually |
| Monetary cost | $0 (or ~$35/month with Entra's custom domain) | $0 |
| Implementation | ~3 weeks | ~1–2 weeks |
| Sign-in page | Provider's, branded | Ours, unchanged look |
| Who runs credential security (rate limits, CAPTCHA, lockout, recovery, email deliverability) | The provider | **Still us** |
| Social sign-in | At the provider, plus Apple | As today; Apple would be another integration |
| Email dependency | Provider sends auth mail | Still ACS, which retires 2028-09-30 ([acs-email-migration](acs-email-migration.md)) |
| Seam for third-party apps | OpenIddict in front of the provider | OpenIddict in front of Identity, as originally planned |

G is cheaper and keeps the UX entirely ours, but it doesn't delegate: we keep owning the login
attack surface, account recovery, and the email path. It's a good fallback if the hosted
provider's sign-in experience turns out to be unacceptable in the Phase 1 trial, and its
passkey pieces aren't wasted if we later move to a provider anyway.

---

## Spotify sign-in is really API authorization

Spotify sign-in does two jobs today. It signs the user in, and it carries a Spotify access and
refresh token (`playlist-modify-public`, `ugc-image-upload`) in the authentication cookie's
properties. `SpotifyPlaylistController`, `PlayListController` and `SongController` call
`HttpContext.AuthenticateAsync()` and hand the result to `AdmAuthentication.TryCreate`, which
builds a `SpotUserAuthentication` that creates playlists in the user's own Spotify account.

Spotify is OAuth 2.0, not OpenID Connect, so **no option above can federate it**, and even if one
could, the Spotify token would stay at the provider and never reach our cookie.

**So Spotify becomes a connected service, not a sign-in method.** That's also simply more
correct:

- A **Connect Spotify** button on the account page (and offered where a playlist action needs
  it) runs the same `AddSpotify` handler, but as a link, not a sign-in.
- The refresh token is stored server-side, encrypted with Data Protection, keyed by user. The
  pattern exists: `ServiceAccountTokenStore` does exactly this for the music4dance Spotify
  service account.
- `AdmAuthentication` reads the user's token from that store instead of from the cookie. The
  cookie gets smaller, and the token survives sign-out and sign-in on another device, which
  fixes the "reconnect Spotify" churn described in
  [music-service-api-calls](../music-services/music-service-api-calls.md).

**Users who sign in only with Spotify** need another way in. Spotify gives us their email
(`user-read-email`), and it's in `ApplicationUser.Email`. At cutover they sign in with an email
code to that address and are linked like everyone else (below). The sign-in page should say
"Used to sign in with Spotify? Use your Spotify email address."

This decoupling is **Phase 0**. It's needed for every option, including G if Spotify sign-in
is ever retired, and it's an improvement on its own.

---

## Migrating existing users

### Recommended: no password migration, link on first sign-in

Every existing account has a confirmed email (registration requires it), so we don't need
passwords to prove who someone is:

1. After cutover, the sign-in page offers **email code**, **passkey**, Google, Facebook and
   Apple. Password is available at the provider for users who want one, but it's not the
   default.
2. A returning user enters their email and types the code they're sent. The provider returns
   `email` and `email_verified: true`.
3. m4d finds no login row for that provider id, finds a user whose `Email` matches and whose
   `EmailConfirmed` is true, **links** the two (an `AspNetUserLogins` row), and signs them in as
   their existing username. They're prompted once to add a passkey.
4. Google and Facebook users do the same through the provider's Google and Facebook buttons. The
   provider's subject id is new to us, so they're linked by verified email in the same way.

**Linking rules** (these are the security boundary of the migration):

- Link only when **both** sides have verified the email: the provider says `email_verified`,
  and our row has `EmailConfirmed`. Otherwise, someone who registers at the provider with
  another person's unverified address could take over their account.
- Never link to pseudo users (`@music4dance.net`, `@spotify.com` emails); they never sign in.
- If more than one user matches (shouldn't happen, since emails are unique), refuse and log it.
- Once linked, the provider id is the key. A later email change at the provider updates
  `ApplicationUser.Email`; it doesn't re-link.

**Users whose email no longer works** can't receive a code. They're the same users who couldn't
reset a forgotten password today. Support handles them by hand (an admin verifies them some
other way and changes the email), and the cutover notice tells everyone to check their email
address first.

**Users who type a username today** (`Login` accepts either a username or an email) will need
to use their email. Entra's username sign-in is in preview, and our usernames allow characters
it may not accept. Show their username on the "welcome back" page after linking, so they
recognize their account.

### Alternative: just-in-time password migration

If dropping passwords is too much change at once:

- **Entra:** an `OnPasswordSubmit` custom authentication extension calls a small endpoint of
  ours, which checks the password against the old `IdentityV2` hash and returns success. Entra
  then stores the password itself and marks the user migrated. Users are bulk-created first
  through Graph (one call per user, throttled; the docs point to a sample migration tool).
  Costs: an endpoint that verifies passwords for anyone who can reach it (it must be locked to
  Entra's calls and rate-limited), and the hashes stay in our database until the migration
  window closes.
- **Auth0:** import the hashes in bulk; no endpoint at all. This is Auth0's main advantage.

Either way, after a fixed window (say 90 days) the remaining hashes are nulled and the stragglers
use email codes. **This plan recommends skipping it**: the email-code path already works for
everyone with a working email, and the JIT endpoint is new attack surface that exists only to
preserve the thing we want to get rid of.

### After cutover

- Keep the old hashes, untouched, for a rollback window (2–4 weeks), with password sign-in
  turned off but not removed.
- Then null `PasswordHash`, and delete the authenticator keys and recovery codes in
  `AspNetUserTokens`, for every user, in a migration recorded in the PR.
- The `backup-*.txt` user section and `LoadUsers` should then stop carrying password hashes.
  Check the backup format so a reload from an old backup doesn't bring them back.

---

## User experience

### New user

| Today | With a hosted provider |
| --- | --- |
| Register page: username, email, password twice, CAPTCHA when escalated | Provider page: email, then the code they're sent (or Google, Facebook, Apple) |
| Confirmation email, click the link, come back, sign in | No separate confirmation step: the code proved the email |
| | Back on music4dance: choose a username, privacy and contact preferences (the existing `ExternalLogin` page, restyled) |
| | Offered a passkey for next time |

Fewer steps overall, and no "check your email and click the link" drop-off, which is where
registrations tend to be lost. The visible change is a round trip to a different-looking page
(and, without the custom domain, a different address).

### Returning user

- **With a passkey:** one tap or biometric prompt. The best experience of any option.
- **With email code:** type the email, switch to the mail app, type six digits. Slower than a
  saved password, which is why the passkey prompt matters.
- **With Google, Facebook or Apple:** as today, plus one more redirect that's usually invisible.
- **Already signed in to the provider** (SSO session): our sign-in is a silent redirect.

### Account pages

- **Change password, 2FA, recovery codes, external logins:** these pages go away. Passkeys and
  sign-in methods are managed at the provider. Entra has no end-user portal, so we'd add a small
  **Sign-in methods** page that lists the user's passkeys through Graph and lets them remove one
  (adding one happens at sign-in).
- **Change email:** an account page action that sends the user through a provider flow which
  verifies the new address, then updates our copy. On Entra this is custom work through Graph.
- **Connected services:** Spotify (Phase 0), and later the "Connected Apps" list from the
  public API plan.
- **Delete account:** our existing flow, plus deleting the user at the provider through Graph.

### Availability

Sign-in now depends on the provider being up. People already signed in keep working on our
cookie; new sign-ins fail during an outage. That's the same dependency Google and Facebook users
have today, extended to everyone. Show a clear "sign-in is temporarily unavailable" message on
remote failure (`HandleRemoteFailure` already redirects with `reason=remote-failure`).

---

## How this fits third-party apps and the OpenIddict plan

The [public API plan](public-api-authorization.md) built an OpenIddict foundation (PR 1)
behind a disabled flag, with authorization code + PKCE for a native app, opaque tokens, a
consent screen we own, and revocation from a Connected Apps page. Two ways to combine that with
a hosted provider:

### Option 1 (recommended): OpenIddict in front, provider behind

```txt
 Third-party app ──ASWebAuthenticationSession──▶ music4dance.net/connect/authorize  (OpenIddict)
                                                    │ not signed in? challenge the cookie
                                                    ▼
                                           login.music4dance.net  (provider: who is this?)
                                                    │
                                                    ▼
                                           music4dance consent page (our copy, our scopes)
                                                    │
 ◀── code ── app's redirect URI ◀───────────────────┘
 app ── code + PKCE verifier ──▶ /connect/token  ──▶ opaque access token + refresh token
```

- OpenIddict keeps everything that's ours by nature: client registration and approval, scopes
  (`songs:read`, `dances:vote`), the consent screen, opaque tokens checked against current
  subscription state, per-client revocation, and `UsageLog` attribution.
- The provider does only what it's good at: proving who the user is. OpenIddict's
  `/connect/authorize` challenges the site's normal sign-in, which now goes to the provider.
  None of the PR 2 design changes; it just never touches a password.
- This is exactly the seam the earlier plan predicted: "once third-party clients authenticate
  against our `/connect/*` endpoints, the credential backend behind those endpoints is an
  implementation detail."
- Cost: the user sees two pages from two hosts in one browser session (sign-in, then our
  consent). Usually the provider step is a silent SSO redirect.

### Option 2: the provider is the authorization server

Register each third-party app in the provider and expose our API's scopes there.

- **Entra:** possible but a poor fit. App registrations are single-tenant and created by us,
  user consent is limited, the consent screen is Microsoft's, access tokens are JWTs that live
  until they expire (no instant revocation), and there's no user-facing "connected apps" list.
  Subscription checks would still need our database on every call.
- **Auth0:** a real option. Third-party apps, user consent and dynamic client registration are
  built in. It would replace OpenIddict entirely. That's a stronger argument for Auth0 if
  several third-party apps become likely.

### What doesn't change

- **The partner API** (`m4d-api`, `api.music4dance.net`) uses API keys and never sees a user. It's
  unaffected by any of this, and stays independent of the web app and of the provider.
- **A first-party music4dance mobile app**, if there's ever one, could sign in to the provider
  directly (Entra's native authentication is aimed at that) and call our API with an
  OpenIddict-issued or provider-issued token. That's a later decision.

---

## Implementation cost

Estimates are for one developer familiar with the code, and include tests and the doc updates
the conventions require.

| Phase | Scope | Estimate | Depends on |
| --- | --- | --- | --- |
| **0. Spotify as a connected service** | Server-side encrypted per-user Spotify token store (reuse the `ServiceAccountTokenStore` pattern); Connect and Disconnect on the account page; `AdmAuthentication` reads from the store, not the cookie; existing Spotify sign-ins seed the store on their next sign-in. | 2–3 days | Nothing. Useful on its own |
| **1. Tenant and sign-in behind a flag** | Create the external tenants while signed in with the business work account, not a personal Microsoft account, since the creator becomes the tenant's first admin. External tenant per environment (test and production; a dev tenant for local work); app registrations; Bicep or a script for what's scriptable; `AddOpenIdConnect("m4d-id")` alongside the existing schemes; claim mapping; the linking rules above; the username page restyled for first-time users; end-session sign-out; a `DelegatedIdentity` feature flag that switches the Login and Register links. Trial on `m4d-test`. | 4–6 days | 0 not required, but Spotify sign-in shouldn't be the only way in for anyone before cutover |
| **2. Account pages** | Sign-in methods page (Graph: list and remove passkeys), change email, delete user at the provider, Connected services. Graph through the web app's managed identity or a client credential with the minimum Graph permissions. | 3–4 days | 1 |
| **3. Cutover** | Notice to users (banner and email); production flag on; password sign-in and registration off, pages kept; monitoring of link failures and support requests for 2–4 weeks. | 2–3 days, spread out | 1, 2 |
| **4. Cleanup** | Null `PasswordHash` and 2FA tokens; drop the password, 2FA, lockout, reset and confirmation pages (about 20 of the 31 page models); retire `/identity/*` rate limiting and CAPTCHA escalation where the pages are gone; stop writing hashes to backups; update [account-management](../users-admin/account-management.md), [bot-and-abuse-defense](../security/bot-and-abuse-defense.md), [hosting-and-identity](../infrastructure/hosting-and-identity.md). | 2–3 days | 3 plus the rollback window |
| **Total** | | **~13–19 days** | |

Optional, later: custom domain through Front Door (half a day once decided), JIT password
migration if chosen (2–3 days, plus a security review), Entra custom email sender (1–2 days).

**Local development and the contributor sandbox.** Contributors can't be expected to have an
Entra tenant. Keep ASP.NET Identity's password sign-in available **in Development only** (the
flag off), so the sandbox and `SeedData` users keep working. The test environment and production
always use the provider. Tests that exercise sign-in keep using Identity's test helpers; the
OIDC callback and the linking rules get their own unit tests with a faked principal.

---

## Risks

| Risk | Mitigation |
| --- | --- |
| Linking by email takes over the wrong account | Link only when both sides verified the email; never to pseudo users; refuse on any ambiguity; log every link with both ids |
| Users can't get in after cutover (dead email, confusion about username vs. email) | Advance notice with "check your email address" before cutover; a clear message on the sign-in page; a manual support path; password sign-in kept dormant for the rollback window |
| Provider outage blocks new sign-ins | Existing cookies keep working; clear remote-failure message; same exposure Google users have today |
| Vendor changes pricing or retires the product | Users and roles stay in our database, and the provider holds only credentials and a subject id. Moving providers later is a repeat of the email-code linking, not a data migration |
| The sign-in page feels foreign | Trial on `m4d-test` first and look at it on a phone; branding and the custom domain; option G is the fallback |
| Admins locked out | At least two `siteAdmin` accounts with passkeys enrolled before cutover; keep one break-glass path documented in a runbook |
| Hidden dependencies on password-era code (security stamp, `RequireConfirmedAccount`, `M4dSignInManager`) | Phase 1 runs side by side behind a flag; a test that every `[Authorize]` page works with a provider-linked user |

---

## Decisions to make

1. **Provider:** Entra External ID (recommended) or Auth0. The deciding questions: how much the
   look of the sign-in page matters, and whether keeping existing passwords without user action
   is worth a non-Azure vendor.
2. **Custom sign-in domain on Entra:** about $35+/month for `login.music4dance.net` through Front
   Door, or $0 with `music4dance.ciamlogin.com`. Recommendation: start on the trial without it,
   decide after seeing it, and turn it on before production if subscribers will see it. Try the
   Cloudflare-only experiment on the trial tenant first (see
   [above](#custom-url-domain-is-front-door-required)), but don't run production on it unless
   Microsoft confirms it's supported.
3. **Passwords at the provider:** allowed as an option, or email code and passkeys only.
   Recommendation: allow them. The point was not holding hashes ourselves; some users want a
   password manager flow.
4. **Password migration:** none (recommended) or just-in-time.
5. **Third-party apps:** OpenIddict in front of the provider (recommended), or the provider as
   the authorization server (only if Auth0 is chosen and several apps are expected).
6. **Measure MAU** with the query above, to confirm every option is free at our scale.

## Open questions

- Does Entra's hosted page allow enough branding to match the site's header and colors on a
  phone? Answer by building the Phase 1 trial.
- The per-MAU rate above 50,000 and the Front Door base fee need confirming in the Azure
  calculator; neither matters unless the custom domain is chosen.
- Can Entra's activity and audit logs go to our Log Analytics workspace, or do we rely on our
  own sign-in logging? (The feature page lists 7-day retention in the tenant.)
- Should `canEdit` and `siteAdmin` accounts be required to use passkeys at the provider (a
  conditional policy), or is that enforced by us after sign-in?
- Email deliverability of Microsoft's one-time codes to our users' providers (especially older
  Hotmail and Yahoo addresses). Check on the trial with real addresses.

---

## Sources

Checked 2026-12-11.

- [Microsoft Entra External ID pricing](https://azure.microsoft.com/pricing/details/microsoft-entra-external-id/)
  and [billing model](https://learn.microsoft.com/entra/external-id/external-identities-pricing)
  (50,000 MAU free; add-ons have no free tier)
- [Supported features in external tenants](https://learn.microsoft.com/entra/external-id/customers/concept-supported-features-customers)
  (sign-in methods, federation list, consent limits, preview labels)
- Custom URL domains: [concept](https://learn.microsoft.com/en-us/entra/external-id/customers/concept-custom-url-domain),
  [how-to](https://learn.microsoft.com/en-us/entra/external-id/customers/how-to-custom-url-domain)
  (Azure Front Door setup), [GA announcement](https://devblogs.microsoft.com/identity/custom-url-domains-ga/),
  and the [Cloudflare integration tutorial](https://learn.microsoft.com/en-us/entra/external-id/customers/tutorial-configure-cloudflare-integration)
- [Migrate users to External ID](https://learn.microsoft.com/entra/external-id/customers/how-to-migrate-users)
  and [custom authentication extensions](https://learn.microsoft.com/entra/external-id/customers/concept-custom-extensions)
  (`OnPasswordSubmit` just-in-time migration)
- [Auth0 pricing](https://auth0.com/pricing) and Auth0 community threads on
  [importing ASP.NET Identity hashes](https://community.auth0.com/t/migrating-users-from-asp-net-identity-core-2-0-to/80990)
- [Clerk pricing change, 2026-02-05](https://clerk.com/changelog/2026-02-05-new-plans-more-value)
- [Logto pricing](https://logto.io/pricing), [Zitadel pricing](https://zitadel.com/pricing/detail)
- [Passkeys in ASP.NET Core Identity (.NET 10)](https://learn.microsoft.com/aspnet/core/security/authentication/passkeys)

## Related

- [public-api-authorization](public-api-authorization.md): the OpenIddict design this plan sits behind, and its earlier identity-provider survey
- [partner-api-standalone-host](partner-api-standalone-host.md): the partner API, unaffected
- [account-management](../users-admin/account-management.md): usernames, roles, deletion and merge, which all stay
- [bot-and-abuse-defense](../security/bot-and-abuse-defense.md): the identity-endpoint layer most of which retires
- [music-service-api-calls](../music-services/music-service-api-calls.md): Spotify user tokens, which Phase 0 moves out of the cookie
- [acs-email-migration](acs-email-migration.md): auth email leaves ACS with this plan; the rest of the site's mail doesn't
- [hosting-and-identity](../infrastructure/hosting-and-identity.md): managed identities, which Graph calls would use
