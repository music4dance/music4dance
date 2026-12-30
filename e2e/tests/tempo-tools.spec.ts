import { expect, test } from "../fixtures/test";

// The two tempo pages: the counter (/home/counter) and the table of dance tempi (/home/tempi).
// Neither uses the song catalog; both keep their settings in the address so a view can be shared.
test("counts a tempo from clicks, and matches dances to it", async ({ page }) => {
  // The counter reads the clock on each click, so drive the clock instead of waiting on it
  await page.clock.install();
  await page.goto("/home/counter");

  const counter = page.locator(".counter-button");
  await expect(counter).toHaveText("Click on each beat");
  await page.clock.pauseAt(Date.now() + 60_000);
  await counter.click();
  for (let i = 0; i < 5; i++) {
    await page.clock.runFor(500);
    await counter.click();
  }

  await expect(page.getByText("BPM: 120.0")).toBeVisible();
  await expect(page.getByText("MPM: 30.0")).toBeVisible();
  await expect(page.locator("#body-content")).toContainText("Cha Cha100-128 BPM");
  await page.clock.runFor(1_000);
  await expect(page).toHaveURL(/tempo=120\.0/);
});

test("opens the counter at the tempo in a shared link", async ({ page }) => {
  await page.goto("/home/counter?numerator=3&tempo=87");
  await expect(page.getByText("BPM: 87.0")).toBeVisible();
  await expect(page.getByText("MPM: 29.0")).toBeVisible();
  await expect(page.getByText("METER: 3/4")).toBeVisible();
  await expect(page.locator("#body-content")).toContainText("Slow Waltz");
});

test("narrows the dance tempi by meter and name, and shares the view", async ({ page }) => {
  await page.goto("/home/tempi");
  const rows = page.locator("tbody tr");
  const all = await rows.count();
  expect(all).toBeGreaterThan(30);

  await page.getByRole("button", { name: "All Meters" }).click();
  await page.getByRole("checkbox", { name: /^2\/4/ }).uncheck();
  await page.getByRole("checkbox", { name: /^4\/4/ }).uncheck();
  await expect(rows.first()).toContainText("3/4");
  const waltzes = await rows.count();
  expect(waltzes).toBeLessThan(all);

  await expect(page).toHaveURL(/meters=3(\/|%2F)4/);
  await page.reload();
  await expect(rows).toHaveCount(waltzes);

  await page.getByPlaceholder("Filter Dances").fill("viennese");
  await expect(rows).toHaveCount(1);
  await expect(rows).toContainText("Viennese Waltz");
});
