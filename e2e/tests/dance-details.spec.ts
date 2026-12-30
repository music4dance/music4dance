import { login } from "../fixtures/auth";
import { resultHrefs, resultLinks } from "../fixtures/search";
import { expect, test } from "../fixtures/test";

// A dance's own page (/dances/{dance}, the dance-details page app): its top ten songs, tempo
// information and tags, and the admin's editor for its description.
const songId = (href: string) => href.match(/details\/([^/?]+)/)![1]!;

test("shows a dance's top ten, and links to the full list", async ({ page }) => {
  await page.goto("/dances/argentine-tango");
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Argentine Tango");
  await expect(page.getByRole("heading", { name: "Tempo Information" })).toBeVisible();

  const topTen = page.locator("#top-ten");
  const links = topTen.locator('a[href*="/song/details/"]');
  await expect(links).toHaveCount(10);

  await topTen.getByRole("heading").getByRole("link", { name: "Argentine Tango" }).click();
  await page.waitForURL(/\/song\/index\?filter=/);
  expect((await resultHrefs(page)).length).toBeGreaterThan(10);
});

test("opens a song from the top ten", async ({ page }) => {
  await page.goto("/dances/argentine-tango");
  const first = page.locator('#top-ten a[href*="/song/details/"]').first();
  const title = (await first.textContent())!.trim();
  const id = songId((await first.getAttribute("href"))!);

  await first.click();
  await page.waitForURL(new RegExp(id));
  await expect(page.getByRole("heading", { level: 1 })).toContainText(title);
});

test("a tag in the dance's cloud leads to a list of its songs", async ({ page }) => {
  await page.goto("/dances/argentine-tango");
  // The song tags are the last cloud on the page. The table above has buttons of the same name.
  await page.locator('[class*="cloud-"]').filter({ hasText: /^\s*Latin\s*$/ }).click();
  await page.getByRole("dialog").locator('a[href*="/song/"]').first().click();
  await page.waitForURL(/\/song\/.*filter=.*Latin/);
  await expect(resultLinks(page).first()).toBeVisible();
});

test("a dance group lists its dances", async ({ page }) => {
  await page.goto("/dances/waltz");
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Waltz");
  await page.locator("#body-content").getByRole("link", { name: /^Slow Waltz/ }).first().click();
  await page.waitForURL(/\/dances\/slow-waltz/);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Slow Waltz");
});

test("an admin edits a dance's description", async ({ page }) => {
  await login(page, "admin");
  await page.goto("/dances/castle-foxtrot");

  const addition = `Edited by a test ${Date.now()}.`;
  const editor = page.locator("#body-content textarea").first();
  const edit = page.getByRole("button", { name: "Edit", exact: true });
  const save = page.getByRole("button", { name: "Save", exact: true });

  await edit.click();
  const original = await editor.inputValue();
  await editor.fill(`${original}\n\n${addition}`);
  await save.click();
  await expect(edit).toBeVisible();
  await page.reload();
  await expect(page.getByText(addition)).toBeVisible();

  // Leave the shared sandbox as it was
  await edit.click();
  await editor.fill(original);
  await save.click();
  await expect(edit).toBeVisible();
  await page.reload();
  await expect(page.getByText(addition)).toHaveCount(0);
});

test("other accounts can't edit a dance", async ({ page }) => {
  await login(page, "editor");
  await page.goto("/dances/castle-foxtrot");
  await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
  await expect(page.getByRole("button", { name: "Edit", exact: true })).toHaveCount(0);
});
