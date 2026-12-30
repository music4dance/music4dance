import type { Page } from "@playwright/test";

import { login } from "../fixtures/auth";
import { resultLinks } from "../fixtures/search";
import { expect, test } from "../fixtures/test";

// Add Song (/song/augment, the augment page app). Looking a song up on Spotify or Apple Music needs
// those services, so this covers the parts before that: the catalog search that comes first, and
// saving a new song, which starts from the admin's property list here.
async function searchCatalog(page: Page, title: string, artist: string): Promise<void> {
  await page.getByPlaceholder("A very danceable song").fill(title);
  await page.getByPlaceholder("An amazing artist").fill(artist);
  await page.getByRole("button", { name: "Search", exact: true }).click();
}

test("asks an anonymous visitor to sign in", async ({ page }) => {
  await page.goto("/song/augment");
  await expect(page.getByText("In order to add songs, you must first")).toBeVisible();
  await expect(page.getByPlaceholder("A very danceable song")).toHaveCount(0);
});

test("finds a song that's already in the catalog and opens it to edit", async ({ page }) => {
  await login(page, "tester");

  await page.goto("/song/advancedsearch?dances=ATN");
  const row = page.locator("tbody tr").first();
  const title = (await row.locator('a[href*="/song/details/"]').first().textContent())!.trim();
  const artist = (await row.locator('a[href*="/song/artist?"]').first().textContent())!.trim();

  await page.goto("/song/augment");
  await searchCatalog(page, title, artist);
  await expect(page.getByText("We found some songs in the music4dance catalog")).toBeVisible();
  // The best match comes first
  const match = page.locator("tbody tr").first();
  await expect(match).toContainText(title);
  await match.getByRole("button", { name: "Edit" }).click();

  await expect(page.getByText("Edit Song: We found this song")).toBeVisible();
  await expect(page.locator("#body-content").getByRole("heading", { level: 1 })).toContainText(title);
  await page.getByRole("button", { name: "Cancel" }).click();
  await expect(page.getByPlaceholder("A very danceable song")).toBeVisible();
});

test("offers the music services when the catalog has no match", async ({ page }) => {
  await login(page, "tester");
  await page.goto("/song/augment");
  await searchCatalog(page, "Zzyzxq", "Qqwvx");
  await expect(page.getByText("No songs matching")).toBeVisible();
  await expect(page.getByRole("button", { name: "Search Spotify" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Search Apple Music" })).toBeVisible();
});

test("adds a new song to the catalog", async ({ page }) => {
  await login(page, "admin");
  const run = Date.now().toString(36);
  const title = `Added Song ${run}`;

  await page.goto("/song/augment");
  await page.getByRole("tab", { name: "Admin" }).click();
  // The search drops songs with no purchase id or no confirmed dance rating, so it has both
  await page.locator("#admin-properties").fill(
    [
      ".Create=",
      "User=admin",
      "Time=01/01/2020 10:00:00 AM",
      `Title=${title}`,
      "Artist=Added Artist",
      "Tempo=120.0",
      "Album:00=Added Album",
      `Purchase:00:SS=e2e${run}`,
      "Tag+=Salsa:Dance",
      "DanceRating=SLS+1",
    ].join("\t"),
  );
  await page.getByRole("button", { name: "Create" }).click();
  await expect(page.getByText("Create Song: This song is new")).toBeVisible();
  await page.getByRole("button", { name: "Add Song" }).click();
  await expect(page.getByText(`Thank you for adding ${title}`)).toBeVisible();

  await page.goto(`/song/advancedsearch?searchString=${encodeURIComponent(title)}`);
  await expect(resultLinks(page)).toHaveText(title);
  await resultLinks(page).click();
  await page.waitForURL(/\/song\/details\//);
  await expect(page.getByRole("heading", { level: 1 })).toContainText(title);
  await expect(page.getByText("Added Album", { exact: true })).toBeVisible();

  // Leave the shared sandbox as it was
  const songId = new URL(page.url()).pathname.split("/").pop();
  await page.goto(`/song/delete?id=${songId}`);
  await page.getByRole("button", { name: "Delete" }).click();
  await page.goto(`/song/advancedsearch?searchString=${encodeURIComponent(title)}`);
  await expect(resultLinks(page)).toHaveCount(0);
});
