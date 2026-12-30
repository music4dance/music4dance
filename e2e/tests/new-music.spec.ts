import { resultHrefs } from "../fixtures/search";
import { expect, test } from "../fixtures/test";

// New Music (/song/newmusic): one list in three orders.
test("switches between added, changed and commented songs", async ({ page }) => {
  await page.goto("/song/newmusic");
  const mode = (name: string) => page.getByRole("button", { name });
  await expect(mode("Recently Added")).toHaveAttribute("aria-pressed", "true");
  const added = await resultHrefs(page);
  expect(added.length).toBeGreaterThan(1);

  await mode("Recently Changed").click();
  await page.waitForURL(/type=Modified/);
  await expect(mode("Recently Changed")).toHaveAttribute("aria-pressed", "true");
  const changed = await resultHrefs(page);
  expect(changed).not.toEqual(added);

  await mode("Recently Commented").click();
  await page.waitForURL(/type=Comments/);
  await expect(mode("Recently Commented")).toHaveAttribute("aria-pressed", "true");
  // Only songs with a comment, so far fewer than the other two
  expect((await resultHrefs(page)).length).toBeLessThan(changed.length);
});
