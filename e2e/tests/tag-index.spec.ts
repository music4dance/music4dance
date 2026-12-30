import { resultLinks } from "../fixtures/search";
import { expect, test } from "../fixtures/test";

// The tag cloud (/tag, the tag-index page app).
test("filters the cloud by tag class, and opens a tag's songs", async ({ page }) => {
  await page.goto("/tag");
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Tag Cloud");

  const tag = (name: string) =>
    page.locator('[class*="cloud-"]').filter({ hasText: new RegExp(`^\\s*${name}\\s*$`) });
  const genre = tag("Swing");
  const tempo = tag("3/4");
  await expect(genre).toBeVisible();
  await expect(tempo).toBeVisible();

  const genres = page.getByRole("button", { name: "musical genre" });
  await genres.click();
  await expect(genre).toHaveCount(0);
  await expect(tempo).toBeVisible();
  await genres.click();

  await genre.click();
  await page
    .getByRole("dialog")
    .getByRole("link", { name: /^List all songs tagged as Swing/ })
    .click();
  await page.waitForURL(/\/song\/filtersearch\?filter=/);
  await expect(resultLinks(page).first()).toBeVisible();
  await expect(page.locator("tbody tr").first()).toContainText("Swing");
});
