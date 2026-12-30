import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

import { expect, test } from "../fixtures/test";

// The sandbox writes the mail it would send to local/mail (FileEmailSender), where the message can
// be read back. Only true of a sandbox running from this checkout.
const mailDirectory = join(import.meta.dirname, "..", "..", "local", "mail");

function confirmationLink(email: string): string | undefined {
  const files = existsSync(mailDirectory) ? readdirSync(mailDirectory) : [];
  const file = files.find((name) => name.endsWith(`_${email}.eml`));
  const link = file && readFileSync(join(mailDirectory, file), "utf-8").match(/http\S*ConfirmEmail[^\s>'"]*/);
  return link ? link[0].replaceAll("&amp;", "&") : undefined;
}

test("registers, confirms the emailed link, and signs in", async ({ page }) => {
  test.skip(!!process.env.M4D_SANDBOX_URL?.trim(), "needs the sandbox's local/mail folder");

  const run = Date.now().toString(36);
  const userName = `e2e${run}`;
  const email = `${userName}@example.com`;
  const password = `Sandbox!${run}A1`;

  await page.goto("/Identity/Account/Register");
  await page.locator("#Input_UserName").fill(userName);
  await page.locator("#Input_Email").fill(email);
  await page.locator("#Input_ConfirmEmail").fill(email);
  await page.locator("#Input_Password").fill(password);
  await page.locator("#Input_ConfirmPassword").fill(password);
  await page.getByRole("button", { name: "Register", exact: true }).click();
  await page.waitForURL(/\/Identity\/Account\/RegisterConfirmation/);

  const signIn = async () => {
    await page.goto("/Identity/Account/Login");
    await page.getByLabel("User Name or Email").fill(userName);
    await page.getByLabel("Password", { exact: true }).fill(password);
    await page.locator("#login-submit").click();
  };

  // Not until the address is confirmed
  await signIn();
  await expect(page).toHaveURL(/\/Identity\/Account\/Login/);
  await expect(page.locator("#account-menu")).toHaveCount(0);

  await expect.poll(() => confirmationLink(email)).toBeTruthy();
  await page.goto(confirmationLink(email)!);
  await expect(page.getByText("Thank you for confirming your email")).toBeVisible();

  await signIn();
  await expect(page.locator("#account-menu").getByText(userName)).toBeVisible();
});
