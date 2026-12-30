import { expect, test as base } from "@playwright/test";

// The suite's own `test`: import it from here, not from @playwright/test. It fails a test whose
// page threw a script error in one of the site's own bundles, even when everything the test looked
// at was fine. Vue logs an error thrown while rendering and carries on without that component, so
// without this a broken row or button goes unnoticed.
//
// Only TypeErrors and the like count: a failed request is logged as an error too, and the sandbox
// answers 503 for the services it has no stand-in for. Only our bundles count, so a run against a
// deployed site isn't at the mercy of the ads and embeds there.
const scriptError = /\b(TypeError|ReferenceError|RangeError|SyntaxError)\b/;
const ownBundle = /\/vclient\//;

export const test = base.extend<{ scriptErrors: string[] }>({
  scriptErrors: [
    async ({ context }, use) => {
      const errors: string[] = [];
      const check = (text: string, url: string) => {
        if (scriptError.test(text) && ownBundle.test(text)) {
          errors.push(`${url}: ${text.split("\n").slice(0, 3).join("\n")}`);
        }
      };
      context.on("console", (message) => {
        if (message.type() === "error") {
          check(message.text(), message.page()?.url() ?? "");
        }
      });
      context.on("weberror", (error) => {
        const thrown = error.error();
        check(`${thrown}\n${thrown.stack ?? ""}`, error.page()?.url() ?? "");
      });

      await use(errors);

      expect(errors, "the pages should not throw script errors").toEqual([]);
    },
    { auto: true },
  ],
});

export { expect };
