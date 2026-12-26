import { expect, type Page, test } from "@playwright/test";

// The links a reader follows from a dance or tag to a filtered song list: the "List all <dance>
// songs" item in DanceModal, the options in TagModal, and the filtersearch URLs that the site
// (and readers' bookmarks) already hold. The 2026-12-26 outage made every one of these return a
// 503 at once. That was a deploy package with no client build, not a filter bug, but these are
// the pages readers noticed first.
//
// Read-only on purpose (no votes, tags or edits), so the suite can also be pointed at a deployed
// site to check it after a deploy:
//   M4D_SANDBOX_URL=https://www.music4dance.net yarn test song-links
// Slow Waltz (SWZ) and the Pop music tag are in the sandbox seed set and in production.

// A results row's title links to its details page.
const resultLinks = (page: Page) => page.locator('a[href*="/song/details/"]');

async function expectSongList(page: Page): Promise<void> {
  await expect(resultLinks(page).first()).toBeVisible();
  // PageFrame's footer: a page with no client build returns 200 from the server but mounts no
  // Vue app, so this only appears when the real bundles loaded.
  await expect(page.getByRole("link", { name: "Music4Dance.net", exact: true })).toBeVisible();
}

test.describe("song list links", () => {
  // Literal URLs, not built with SongFilter: these are the shapes already out in the world
  // (copied from the dance and tag links on the live site), and they have to keep working
  // whatever the filter classes do next.
  const urls = [
    {
      name: "dance modal: list all songs",
      url: "/song/search/?dances=SWZ",
    },
    {
      name: "advanced search: dance",
      url: "/song/filtersearch?filter=v2-advanced-SWZ",
    },
    {
      name: "advanced search: tag",
      url: "/song/filtersearch?filter=v2-advanced-----------%2BPop%3AMusic",
    },
    {
      name: "filter search: dance and tag",
      url: "/song/filtersearch?filter=v2-filtersearch-SWZ-Dances---------%2BPop%3AMusic",
    },
  ];

  for (const { name, url } of urls) {
    test(name, async ({ page }) => {
      const response = await page.goto(url);
      expect(response?.status()).toBe(200);
      await expectSongList(page);
    });
  }

  test("dance modal's list-all link opens that dance's songs", async ({ page }) => {
    await page.goto("/song/search/?dances=SWZ");
    await expect(resultLinks(page).first()).toBeVisible();

    // A results row's DanceButton reads "<dance> <votes>"; the bare "Slow Waltz" button above
    // the table belongs to the filter summary, not a song.
    await page
      .getByRole("button", { name: /^Slow Waltz \d+$/ })
      .first()
      .click();
    const modal = page.getByRole("dialog");
    const listAll = modal.getByRole("link", {
      name: "List all Slow Waltz songs.",
    });
    await expect(listAll).toBeVisible();

    await listAll.click();
    await page.waitForURL(/\/song\/search\/\?dances=SWZ/);
    await expectSongList(page);
  });

  test("tag modal's filter link opens a filtered list", async ({ page }) => {
    await page.goto("/song/filtersearch?filter=v2-advanced-----------%2BPop%3AMusic");
    await expect(resultLinks(page).first()).toBeVisible();

    await page.getByRole("button", { name: "Pop", exact: true }).first().click();
    const modal = page.getByRole("dialog");
    // TagHandler.getAvailableOptions decides which options appear; whichever comes first is a
    // song list link.
    const option = modal.locator('a[href*="/song/"]').first();
    await expect(option).toBeVisible();

    await option.click();
    await page.waitForURL(/\/song\//);
    await expectSongList(page);
  });
});
