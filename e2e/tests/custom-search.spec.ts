import type { Page } from "@playwright/test";

import { submitAdvancedSearch } from "../fixtures/search";
import { expect, test } from "../fixtures/test";

// Builds a dance+tag filter through the real advanced-search UI (DanceSelector +
// TagQuerySelector, both backed by DanceQueryItem/Tag.fromParts - see CLAUDE.md's "Filter / Tag
// Construction") and asserts the resulting /song/filtersearch?filter= URL actually carries that
// shape. SongFilter.encodedQuery (m4d/ClientApp/src/models/SongFilter.ts) is a plain
// percent-encoded hyphen-delimited string, not an opaque blob, so a manual-construction
// regression in the UI would show up here as a literally wrong query string, not just a passing
// unit test on the class library itself.

// DanceSelector, TagQuerySelector's Include/Exclude, and TagListEditor's "Add Tags" are all thin
// wrappers around TagSelector.vue, whose root BDropdown carries a shared "tag-dropdown" class -
// closed instances stay in the DOM (Playwright's ":visible" can't tell them apart, since
// bootstrap-vue-next's own close animation doesn't reliably zero out offsetWidth/offsetHeight),
// so scope by the specific toggle button's own dropdown wrapper instead.
function tagDropdown(page: Page, buttonName: string) {
  return page.locator(".tag-dropdown", { has: page.getByRole("button", { name: buttonName }) });
}

test("builds a dance+tag filter through the custom search UI", async ({ page }) => {
  await page.goto("/song/advancedsearchform");
  // The fixed-position cookie-consent banner can overlap controls further down the form (the
  // Song Tags section, once a dance chip has been added above it) and silently swallow clicks.
  await page.getByRole("button", { name: "dismiss cookie message" }).click();

  const dances = tagDropdown(page, "Choose Dances");
  await dances.getByRole("button", { name: "Choose Dances" }).click();
  await dances.locator('input[type="search"]').fill("argentine tango");
  await dances.getByText("Argentine Tango (Tango Argentino)", { exact: true }).click();
  // Give the Dances dropdown's own close/focus-trap teardown a moment to finish before opening
  // another one - starting that teardown and this dropdown's open in the same tick has caused
  // the newly-opened menu to be immediately torn down too.
  await expect(dances.getByRole("button", { name: "Choose Dances" })).toHaveAttribute(
    "aria-expanded",
    "false",
  );
  // aria-expanded flips before the dropdown's own focus-trap teardown/animation actually
  // finishes - opening the next dropdown in that window has intermittently torn the new one
  // down again (see the ".tag-dropdown" comment above).
  await page.waitForTimeout(300);

  const includeTags = tagDropdown(page, "Choose Tags to Include");
  await includeTags.getByRole("button", { name: "Choose Tags to Include" }).click();
  await includeTags.locator('input[type="search"]').fill("pop");
  await includeTags.getByText("Pop (musical genre)", { exact: true }).click();
  await expect(includeTags.getByRole("button", { name: "Choose Tags to Include" })).toHaveAttribute(
    "aria-expanded",
    "false",
  );
  await page.waitForTimeout(300);

  await submitAdvancedSearch(page, "Dance Rating (Argentine Tango)");

  const url = new URL(page.url());
  const filter = decodeURIComponent(url.searchParams.get("filter") ?? "");
  expect(filter).toContain("ATN");
  expect(filter).toContain("+Pop:Music");

  await expect(page.getByRole("link", { name: "Ex's & Oh's" })).toBeVisible();
});
