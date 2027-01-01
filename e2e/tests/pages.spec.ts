import type { Page } from "@playwright/test";

import { login } from "../fixtures/auth";
import { expect, test } from "../fixtures/test";

// Every page that has no spec of its own: it loads, its Vue app mounts with the expected heading,
// and (through the suite's `test`) it throws no script errors. A page that does more than show
// content belongs in its own spec instead.
const publicPages: [string, string][] = [
  ["/home/about", "About"],
  ["/home/contribute", "Contribute to music4dance.net"],
  ["/home/credits", "Credits"],
  ["/home/faq", "Frequently Asked Questions"],
  ["/home/info", "Info"],
  ["/home/privacypolicy", "Privacy Policy"],
  ["/home/readinglist", "Reading List"],
  ["/home/sitemap", "Site Map"],
  ["/home/termsofservice", "Web Site Terms and Conditions of Use"],
  ["/dances/ballroom-competition-categories", "Competition Ballroom Dancing"],
  ["/dances/country", "Country Western Competition Dancing"],
  ["/dances/international-standard", "International Standard"],
  ["/dances/wedding-music", "Wedding Dance Music"],
  ["/customsearch?name=holiday", "Holiday Dance Music"],
  ["/customsearch?name=halloween", "Halloween Dance Music"],
  ["/song/rawsearchform", "Raw Search"],
];

const memberPages: [string, string][] = [
  ["/users/info/dwgray", "Info for"],
  ["/searches", "My Searches"],
];

const adminPages: [string, string][] = [
  ["/admin", "Administration"],
  ["/admin/status", "Long Running Task Status"],
  ["/applicationusers", "User Administrator"],
  ["/activitylog", "Activity Log"],
  ["/playlist/index?type=SongsFromSpotify", "SongsFromSpotify Playlists"],
  ["/tag/list", "Tag List"],
];

async function expectPage(page: Page, url: string, heading: string): Promise<void> {
  const response = await page.goto(url);
  expect(response?.status()).toBe(200);
  await expect(page.locator("#body-content").getByRole("heading", { level: 1 })).toContainText(
    heading,
  );
}

for (const [url, heading] of publicPages) {
  test(`${url} loads`, async ({ page }) => {
    await expectPage(page, url, heading);
  });
}

test("the member pages load", async ({ page }) => {
  await login(page, "tester");
  for (const [url, heading] of memberPages) {
    await test.step(url, () => expectPage(page, url, heading));
  }
});

test("the admin pages load for an admin", async ({ page }) => {
  await login(page, "admin");
  for (const [url, heading] of adminPages) {
    await test.step(url, () => expectPage(page, url, heading));
  }
});

test("an error message is shown as text, not HTML", async ({ page }) => {
  await login(page, "admin");
  const id = "<img id='injected' src='/favicon.ico'>";

  await page.goto(`/playlist/delete?id=${encodeURIComponent(id)}`);

  await expect(page.locator("#body-content")).toContainText(`Playlist ${id} not found.`);
  await expect(page.locator("#injected")).toHaveCount(0);
});

test("the admin pages turn other accounts away", async ({ page }) => {
  await login(page, "tester");
  for (const [url] of adminPages) {
    await test.step(url, async () => {
      await page.goto(url);
      await expect(page).toHaveURL(/AccessDenied/);
    });
  }
});
