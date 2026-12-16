import { expect, type Page, test } from "@playwright/test";

import { login } from "../fixtures/auth";
import { findSeededSong } from "../fixtures/songs";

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

    // #sort is `required` and its default option binds to null (see custom-search.spec.ts)
    await page.locator("#sort").selectOption({ label: "Title" });

    const submit = page.getByRole("button", {
      name: "Submit",
      exact: true,
    });
    await expect(async () => {
      await submit.click();
      await expect(page).toHaveURL(/\/song\/filtersearch\?filter=/, {
        timeout: 3_000,
      });
    }).toPass({ timeout: 20_000 });

    const filter = decodeURIComponent(new URL(page.url()).searchParams.get("filter") ?? "");
    expect(filter).toContain("me|d:ATN");

    await expect(page.locator(`a[href*="/song/details/${songId}"]`).first()).toBeVisible();
  } finally {
    await undoMyChanges(page, songId);
  }
});
