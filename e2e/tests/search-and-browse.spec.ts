import {
  dismissCookieBanner,
  resultHrefs,
  resultLinks,
  resultTempos,
  submitAdvancedSearch,
} from "../fixtures/search";
import { expect, test } from "../fixtures/test";

// Regression-tests SongIndexLocal.Search (L1f, Option A) through its real caller,
// SongSearch.Search() - build a dance+tag filter through the advanced-search UI, confirm the
// results list, then browse into one specific result's song-details page. See
// architecture/dev-testing/playwright-e2e-testing.md's Tier 1 table.
test("filters by dance and tag, then browses into a result", async ({ page }) => {
  await page.goto("/song/advancedsearch?dances=ATN&tags=Pop:Music");

  // Assert there's at least one match, not an exact count - the seed dataset (and this filter's
  // match against it) can reasonably change without this test's purpose (filter works, browsing
  // into a result works) being affected.
  const results = page.locator('a[href*="/song/details/"]');
  await expect(results.first()).toBeVisible();

  // Browse into whichever result comes first, rather than a hardcoded title - self-consistent
  // (the details page should show the exact title we clicked) instead of coupled to one specific
  // seeded song.
  const title = await results.first().textContent();
  await results.first().click();
  await page.waitForURL(/\/song\/details\//);

  await expect(page.getByRole("heading", { level: 1 })).toContainText(title!.trim());
});

// West Coast Swing has enough seeded songs for several pages of 25
const manySongs = "/song/filtersearch?filter=v2-advanced-WCS-Title";

const inOrder = (values: number[]) => values.every((v, i) => i === 0 || values[i - 1]! <= v);

test("sorts by a column header, and reverses on a second click", async ({ page }) => {
  await page.goto(manySongs);
  const header = page.getByRole("columnheader").locator("#Tempo");

  await header.click();
  await page.waitForURL(/WCS-Tempo(&|$)/);
  const slowest = await resultTempos(page);
  expect(slowest.length).toBeGreaterThan(1);
  expect(inOrder(slowest), `slowest first: ${slowest}`).toBe(true);

  await header.click();
  await page.waitForURL(/WCS-Tempo_desc/);
  const fastest = await resultTempos(page);
  expect(inOrder([...fastest].reverse()), `fastest first: ${fastest}`).toBe(true);
  expect(fastest[0]).toBeGreaterThan(slowest[0]!);
});

test("pages through every result once", async ({ page }) => {
  await page.goto(manySongs);
  const footer = page.getByText(/of \d+ \(\d+ songs found\)/);
  const [, pages, songs] = (await footer.textContent())!.match(/of (\d+) \((\d+) songs/)!.map(Number);
  expect(pages).toBeGreaterThan(1);

  const seen = await resultHrefs(page);
  for (let n = 2; n <= pages!; n++) {
    // The page list for the first step, then the page number box
    if (n === 2) {
      await page.locator(".pagination").getByText("2", { exact: true }).click();
    } else {
      const box = page.getByLabel("Page number");
      await box.fill(String(n));
      await box.press("Enter");
    }
    await page.waitForURL(new RegExp(`page=${n}`));
    await expect(page.getByLabel("Page number")).toHaveValue(String(n));
    seen.push(...(await resultHrefs(page)));
  }

  // The links carry the filter, page included, so compare the songs alone
  const ids = seen.map((href) => href.match(/details\/([^/?]+)/)![1]);
  expect(ids).toHaveLength(songs!);
  expect(new Set(ids).size).toBe(songs);
});

test("limits the results to a tempo range", async ({ page }) => {
  await page.goto("/song/advancedsearchform");
  await dismissCookieBanner(page);
  await page.locator("#tempo-min").fill("110");
  await page.locator("#tempo-max").fill("120");
  await submitAdvancedSearch(page, "Tempo");

  const tempos = await resultTempos(page);
  // The search allows half a beat either side, and the list rounds to whole beats
  expect(Math.min(...tempos)).toBeGreaterThanOrEqual(110);
  expect(Math.max(...tempos)).toBeLessThanOrEqual(121);
});

test("says so when nothing matches", async ({ page }) => {
  await page.goto("/song/advancedsearch?searchString=zzyzxqqwv");
  await expect(page.getByText("No songs found for this search.")).toBeVisible();
});

test("suggests songs in the header search box, and finds them", async ({ page }) => {
  await page.goto("/song/advancedsearch?dances=WCS");
  const title = (await resultLinks(page).first().textContent())!.trim();

  await page.goto("/");
  const box = page.locator("#search-text");
  await box.fill(title.slice(0, 8));
  // Each suggestion is quoted, to search for the exact phrase
  await expect
    .poll(() => page.locator("#search-text-suggestions option").allTextContents())
    .toContainEqual(expect.stringContaining(title));

  await box.fill(title);
  await box.press("Enter");
  await page.waitForURL(/\/search\?search=/);
  await expect(resultLinks(page).filter({ hasText: title }).first()).toBeVisible();
});
