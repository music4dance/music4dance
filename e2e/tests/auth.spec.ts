import type { Locator, Page } from "@playwright/test";

import { credentialsFor, login, type SandboxTier } from "../fixtures/auth";
import { expect, test } from "../fixtures/test";

// MainMenu.vue renders `{{ context.userName }}` when MenuContext.userName is set (and a
// "Login" nav item otherwise), and gates a whole "Admin" nav dropdown (#admin-menu) on
// `context.isAdmin`. Both come from the server-provided MenuContext, so this is a real check
// that the seeded accounts' roles (architecture/dev-testing/contributor-test-environments.md, L1d)
// actually gate the UI, not just that the accounts exist.
const tiers: SandboxTier[] = ["admin", "editor", "tester"];

test.describe("auth", () => {
  for (const tier of tiers) {
    test(`logs in as the seeded ${tier} account`, async ({ page }) => {
      await login(page, tier);

      // Scoped to the account dropdown specifically (MainMenu.vue's
      // <BNavItemDropdown id="account-menu">), not the whole navbar - a bare #mainMenu-wide text
      // search for the username is ambiguous, e.g. "admin" also matches the "Admin" nav dropdown
      // and its "Admin Search" item via Playwright's case-insensitive substring match.
      const accountMenu = page.locator("#account-menu");
      const { userName } = credentialsFor(tier);
      await expect(accountMenu.getByText(userName, { exact: false })).toBeVisible();

      const adminMenu = page.locator("#admin-menu");
      if (tier === "admin") {
        await expect(adminMenu).toBeVisible();
      } else {
        await expect(adminMenu).toHaveCount(0);
      }
    });
  }

  // The filter is a value inside the login page's ReturnUrl, and each of these characters has been
  // lost or split the filter on the way
  test("signing in from a search brings all of it back", async ({ page }) => {
    const words = "Rock & Roll+café~jay-z";
    const filter = `v2-Index-CHA-.-${words.replaceAll("-", "\\-")}-.-+me|d:CHA`;
    const { userName, password } = credentialsFor("tester");

    await page.goto(`/song/filtersearch?filter=${encodeURIComponent(filter)}`);
    await page.getByLabel("User Name or Email").fill(userName);
    await page.getByLabel("Password", { exact: true }).fill(password);
    await page.locator("#login-submit").click();

    await page.waitForURL((url) => url.pathname.toLowerCase() === "/song/advancedsearchform");
    await expect(page.locator("#search-string-group input").first()).toHaveValue(words);
  });

  // The pages that link to the login page themselves, with "Cha Cha, not tagged Rock & Roll": a search
  // that has songs to click on
  const filter = "v2-Index-CHA-.-.-.-.-.-.-.-.-.-\\-Rock & Roll:Music";
  const links: [string, string, (page: Page) => Locator][] = [
    ["a like button", "/song/filtersearch", (page) => page.getByLabel(/^Log in to like/)],
    ["a vote button", "/song/filtersearch", (page) => page.getByLabel("Sign in to vote")],
    [
      "the CSV export",
      "/song/exportplaylist",
      (page) => page.getByRole("link", { name: "signed in" }),
    ],
    [
      "Create Spotify",
      "/song/createspotify",
      (page) => page.getByRole("link", { name: "signed in" }),
    ],
  ];
  for (const [name, from, link] of links) {
    test(`signing in from ${name} brings the whole search back`, async ({ page }) => {
      const { userName, password } = credentialsFor("tester");
      await page.goto(`${from}?filter=${encodeURIComponent(filter)}`);
      await link(page).first().click();
      await page.getByLabel("User Name or Email").fill(userName);
      await page.getByLabel("Password", { exact: true }).fill(password);
      await page.locator("#login-submit").click();

      await page.waitForURL((url) => url.pathname.toLowerCase() === from);
      expect(new URL(page.url()).searchParams.get("filter")).toBe(filter);
    });
  }
});
