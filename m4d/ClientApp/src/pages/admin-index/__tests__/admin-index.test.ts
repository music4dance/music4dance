import { describe, expect, test } from "vitest";
import { loadTestPage, testPageSnapshot } from "@/helpers/TestPageSnapshot";
import { adminNav } from "@/config/adminNav";
import App from "../App.vue";

describe("Admin index", () => {
  test("Renders the admin index page", () => {
    testPageSnapshot(App);
  }, 100000);

  test("lists every section, with an anchor, and every page", () => {
    const wrapper = loadTestPage(App);

    adminNav.forEach((section) => {
      const block = wrapper.find(`section#${section.key}`);
      expect(block.exists()).toBe(true);
      expect(block.find("h2").text()).toBe(section.title);
      const hrefs = block.findAll("a").map((a) => a.attributes("href"));
      expect(hrefs).toEqual(section.items.map((i) => i.href));
    });
  });
});
