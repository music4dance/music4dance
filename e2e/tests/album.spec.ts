import { resultLinks } from "../fixtures/search";
import { findSeededSong } from "../fixtures/songs";
import { expect, test } from "../fixtures/test";

// The album page (/song/album?title=), reached from a song's own album list.
test("lists an album's songs, and links back to each", async ({ page }) => {
  const songId = await findSeededSong(page, "WCS");
  await page.goto(`/song/details/${songId}`);
  const title = (await page.getByRole("heading", { level: 1 }).textContent())!;

  const albums = page.locator('a[href*="/song/album?title="]');
  await expect(albums.first()).toBeVisible();
  const count = await albums.count();
  const album = (await albums.first().textContent())!.trim();
  await albums.first().click();
  await page.waitForURL(/\/song\/album\?title=/);

  await expect(page.getByRole("heading", { level: 1 })).toContainText(`Album: ${album}`);
  const song = page.locator(`a[href*="/song/details/${songId}"]`);
  await expect(song).toBeVisible();
  expect(title).toContain((await song.textContent())!.trim());

  // The album page works on a copy trimmed to the one album; the song itself keeps them all
  await song.click();
  await page.waitForURL(new RegExp(songId));
  await expect(albums).toHaveCount(count);
});

test("an unknown album is an empty list, not an error", async ({ page }) => {
  const response = await page.goto("/song/album?title=No%20Such%20Album%20Zzyzx");
  expect(response?.status()).toBe(200);
  await expect(page.getByRole("heading", { level: 1 })).toContainText("No Such Album Zzyzx");
  await expect(resultLinks(page)).toHaveCount(0);
});
