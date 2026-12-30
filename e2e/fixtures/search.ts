import { expect, type Page } from "@playwright/test";

// A results row's title links to its details page.
export const resultLinks = (page: Page) => page.locator('a[href*="/song/details/"]');

export async function resultHrefs(page: Page): Promise<string[]> {
  await expect(resultLinks(page).first()).toBeVisible();
  return resultLinks(page).evaluateAll((links) => links.map((a) => a.getAttribute("href")!));
}

// The Tempo column, top to bottom. Each tempo in a song table links to the tempi page.
export async function resultTempos(page: Page): Promise<number[]> {
  const tempos = page.locator('tbody a[href="/home/tempi"]');
  await expect(tempos.first()).toBeVisible();
  return (await tempos.allTextContents()).map(Number);
}

// The fixed-position cookie banner can overlap controls further down a long page and silently
// swallow clicks. It only shows until dismissed.
export async function dismissCookieBanner(page: Page): Promise<void> {
  const dismiss = page.getByRole("button", { name: "dismiss cookie message" });
  if (await dismiss.isVisible()) {
    await dismiss.click();
  }
}

// Submits the advanced search form. #sort is `required`, and its "Default: ..." option binds to a
// null value, which HTML5 validation treats as unselected, so the form silently refuses to submit
// until a real option is chosen. The click is retried because BForm's :validated re-render
// occasionally swaps the button out from under it.
export async function submitAdvancedSearch(page: Page, sort: string): Promise<void> {
  await page.locator("#sort").selectOption({ label: sort });
  const submit = page.getByRole("button", { name: "Submit", exact: true });
  await expect(async () => {
    await submit.click();
    await expect(page).toHaveURL(/\/song\/filtersearch\?filter=/, { timeout: 3_000 });
  }).toPass({ timeout: 20_000 });
}
