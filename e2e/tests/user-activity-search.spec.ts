import type { Page } from "@playwright/test";

import { login } from "../fixtures/auth";
import { dismissCookieBanner, submitAdvancedSearch } from "../fixtures/search";
import { findSeededSong, saveSongChanges } from "../fixtures/songs";
import { expect, test } from "../fixtures/test";

// Builds a user activity search ("songs I voted for Argentine Tango") through the Advanced Search
// form's activity rows and checks it finds a song the tester just voted for. The vote clause
// takes the in-memory predicate path (FilteredSearchService) until the UserVotes index field is
// read, so this covers the planner, the replay and the list cache end to end. See
// architecture/search/song-search-service.md.
const danceName = "Argentine Tango";

const danceRow = (page: Page) => page.locator(".list-group-item", { hasText: danceName });

async function castUpVote(page: Page) {
  await danceRow(page)
    .getByRole("button", {
      name: /^Click here to vote for this song being danceable/,
    })
    .click();
  const voteButton = page.getByRole("button", { name: "Vote", exact: true });
  if (await voteButton.isVisible().catch(() => false)) {
    await voteButton.click();
  }
  await page.getByRole("button", { name: "Save Changes" }).click();
  await expect(page.getByRole("button", { name: "Undo My Changes" })).toBeVisible();
}

async function undoMyChanges(page: Page, songId: string) {
  await page.goto(`/song/details/${songId}`);
  await page.getByRole("button", { name: "Undo My Changes" }).click();
  await page.getByRole("button", { name: "YES", exact: true }).click();
  await page.waitForURL(/\/song\/details\//);
  await expect(page.getByRole("button", { name: "Undo My Changes" })).toHaveCount(0);
}

test("finds the songs the signed-in user voted for through an activity row", async ({ page }) => {
  await login(page, "tester");

  const songId = await findSeededSong(page, "ATN");
  await page.goto(`/song/details/${songId}`);
  await castUpVote(page);

  try {
    await page.goto("/song/advancedsearchform");
    const dismiss = page.getByRole("button", {
      name: "dismiss cookie message",
    });
    if (await dismiss.isVisible().catch(() => false)) {
      await dismiss.click();
    }

    await page.locator("#add-activity").click();
    const row = page.locator(".activity-row").first();
    await expect(row.locator(".activity-action")).toHaveValue("d");

    // The row's DanceSelector is a TagSelector dropdown like the page's own (see
    // custom-search.spec.ts), scoped here to the row
    await row.getByRole("button", { name: "Choose Dances" }).click();
    await row.locator('input[type="search"]').fill("argentine tango");
    await row.getByText("Argentine Tango (Tango Argentino)", { exact: true }).click();
    await expect(row.getByRole("button", { name: "Choose Dances" })).toHaveAttribute(
      "aria-expanded",
      "false",
    );

    await expect(page.locator(".alert-success")).toContainText(
      "including songs I voted for Argentine Tango",
    );

    await submitAdvancedSearch(page, "Title");

    const filter = decodeURIComponent(new URL(page.url()).searchParams.get("filter") ?? "");
    expect(filter).toContain("me|d:ATN");

    await expect(page.locator(`a[href*="/song/details/${songId}"]`).first()).toBeVisible();
  } finally {
    await undoMyChanges(page, songId);
  }
});

// A tag under one of a song's dances is found by a tag row for that dance and not by one for
// another. The tag name is unique: the sandbox is shared, and reused across local runs.
test("finds a tag on the dance it was added to", async ({ page }) => {
  await login(page, "tester");

  const songId = await findSeededSong(page, "ATN");
  const songLink = page.locator(`a[href*="/song/details/${songId}"]`).first();
  const tagName = `E2EDanceTag${Date.now()}`;
  await page.goto(`/song/details/${songId}`);
  await dismissCookieBanner(page);

  const danceTags = page.locator('[data-edit-target="dance-tags"][data-dance-id="ATN"]');
  await danceTags.getByRole("button", { name: "Edit tags" }).click();
  await danceTags.getByRole("button", { name: "Add Tags" }).click();
  await danceTags.locator('input[type="search"]').fill(tagName);
  await danceTags.getByText(`${tagName} (other)`, { exact: true }).click();
  await saveSongChanges(page);

  try {
    await page.goto("/song/advancedsearchform");
    await dismissCookieBanner(page);
    await page.locator("#add-activity").click();
    const row = page.locator(".activity-row").first();
    await row.locator(".activity-action").selectOption({ label: "tagged" });
    await row.getByRole("button", { name: "Choose a Tag" }).click();
    await row.locator('input[type="search"]').first().fill(tagName);
    await row.getByText(`${tagName} (other)`, { exact: true }).click();

    const dances = row.locator(".activity-tag-dances");
    await dances.getByRole("button", { name: "Choose Dances" }).click();
    await dances.locator('input[type="search"]').fill("argentine tango");
    await dances.getByText("Argentine Tango (Tango Argentino)", { exact: true }).click();
    await expect(page.locator(".alert-success")).toContainText(
      `including songs I tagged ${tagName} for Argentine Tango`,
    );

    await submitAdvancedSearch(page, "Title");
    await expect(songLink).toBeVisible();

    // The same search for a dance the tag isn't on. Only the scope names ATN.
    await page.goto(page.url().replace("ATN", "SWZ"));
    await expect(page.locator("body")).toContainText(`${tagName} for Slow Waltz`);
    await expect(songLink).toHaveCount(0);
  } finally {
    await undoMyChanges(page, songId);
  }
});
