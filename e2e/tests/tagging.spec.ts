import type { Locator, Page } from "@playwright/test";

import { login } from "../fixtures/auth";
import { findSeededSong } from "../fixtures/songs";
import { expect, test } from "../fixtures/test";

// Adds and removes tags on a seeded song via TagListEditor.vue, verifying they round-trip through
// the song's tag list. Uses fabricated tag names (via TagCategorySelector's add-a-new-tag
// affordance) rather than existing tags.json entries, so the tests can't collide with a tag the
// seeded song already carries - see architecture/dev-testing/playwright-e2e-testing.md's Tier 1
// table. Per CLAUDE.md, this indirectly guards that tag strings stay built via Tag.fromParts rather
// than hand-constructed, since a manual-construction regression would show up here as a tag that
// silently fails to apply.
//
// Each test uses its own unique tag name: m4d.Sandbox is one shared in-memory process (and is
// reused across local runs), so a fixed name would already be one of tester's own tags on the
// next test or run - TagCategorySelector then (correctly) stops offering it to add.
const uniqueTagName = () => `E2ETag${Date.now()}`;

// One click has to do it, even while the tag picker's menu is still fading out
async function saveAndWaitForViewMode(saveChanges: Locator, editTags: Locator) {
  await saveChanges.click();
  await expect(editTags).toBeVisible();
}

async function openSongDetails(page: Page, songId: string) {
  await page.goto(`/song/details/${songId}`);
  // The fixed-position cookie-consent banner can overlap controls further down this long page
  // and silently swallow clicks. It only shows until dismissed, so it may be gone on a reload.
  const dismiss = page.getByRole("button", { name: "dismiss cookie message" });
  if (await dismiss.isVisible()) {
    await dismiss.click();
  }

  const songTags = page.locator('[data-edit-target="song-tags"]');
  return {
    songTags,
    editTags: songTags.getByRole("button", { name: "Edit tags" }),
    saveChanges: page.getByRole("button", { name: "Save Changes" }),
    // Scoped to the song-tags block - a newly-added tag also shows up as a "button" in the
    // change-history log further down the page, which would otherwise make this ambiguous.
    tagButton: (tagName: string) => songTags.getByRole("button", { name: tagName, exact: true }),
  };
}

async function addTag(page: Page, songId: string, tagName: string) {
  const { songTags, editTags, saveChanges, tagButton } = await openSongDetails(page, songId);

  await editTags.click();
  await songTags.getByRole("button", { name: "Add Tags" }).click();
  await songTags.locator('input[type="search"]').fill(tagName);
  await songTags.getByText(`${tagName} (other)`, { exact: true }).click();
  await saveAndWaitForViewMode(saveChanges, editTags);

  await expect(tagButton(tagName)).toBeVisible();
}

test("adds a tag on a seeded song", async ({ page }) => {
  await login(page, "tester");

  const songId = await findSeededSong(page, "ATN");
  await addTag(page, songId, uniqueTagName());
});

test("saves with one click while the tag picker is open", async ({ page }) => {
  await login(page, "tester");

  const songId = await findSeededSong(page, "ATN");
  const tagName = uniqueTagName();
  const { songTags, editTags, saveChanges, tagButton } = await openSongDetails(page, songId);
  await editTags.click();
  const addTags = songTags.getByRole("button", { name: "Add Tags" });
  await addTags.click();
  await songTags.locator('input[type="search"]').fill(tagName);
  await songTags.getByText(`${tagName} (other)`, { exact: true }).click();
  await expect(songTags.locator('input[type="search"]')).toBeHidden();

  await addTags.click();
  await expect(songTags.locator('input[type="search"]')).toBeFocused();
  await saveAndWaitForViewMode(saveChanges, editTags);

  await expect(tagButton(tagName)).toBeVisible();
});

// The server caches the tag vocabulary it sends to pages, so a new tag has to invalidate it. A
// second browser context has no sessionStorage copy of the tag: only the server can offer it.
test("offers a new tag in Advanced Search to a new session", async ({ page, browser }) => {
  await login(page, "tester");
  // Fills the cache before the tag exists
  await page.goto("/song/advancedsearchform");

  const songId = await findSeededSong(page, "ATN");
  const tagName = uniqueTagName();
  await addTag(page, songId, tagName);

  const context = await browser.newContext();
  try {
    const fresh = await context.newPage();
    await login(fresh, "tester");
    await fresh.goto("/song/advancedsearchform");
    await fresh.locator("#add-activity").click();
    const row = fresh.locator(".activity-row").first();
    await row.locator(".activity-action").selectOption({ label: "tagged" });
    await row.getByRole("button", { name: "Choose a Tag" }).click();
    // The row's second search box picks the dances the tag is on
    await row.locator('input[type="search"]').first().fill(tagName);
    await expect(row.getByText(`${tagName} (other)`, { exact: true })).toBeVisible();
  } finally {
    await context.close();
  }
});

// Removes the tag after a full page reload, which is the path that used to break: tester is a
// private (Privacy == 0) account, and the server anonymized the viewer's own history entries to
// their user id, so after a reload their own tag showed up under "Others' Tags" - not removable,
// and offered to add again (a second Tag+ that one Tag- then couldn't cancel out).
test("removes a previously-added tag from a seeded song", async ({ page }) => {
  await login(page, "tester");

  const songId = await findSeededSong(page, "ATN");
  const tagName = uniqueTagName();
  await addTag(page, songId, tagName);

  const { songTags, editTags, saveChanges, tagButton } = await openSongDetails(page, songId);
  await editTags.click();
  await songTags
    .locator(".list-inline-item", { hasText: tagName })
    .getByRole("button", { name: "Remove tag" })
    .click();
  await saveAndWaitForViewMode(saveChanges, editTags);
  await expect(tagButton(tagName)).toHaveCount(0);

  await page.reload();
  await expect(songTags.getByRole("button", { name: "Edit tags" })).toBeVisible();
  await expect(tagButton(tagName)).toHaveCount(0);
});
