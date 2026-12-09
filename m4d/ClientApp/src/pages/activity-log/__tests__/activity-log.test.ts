import { describe, test, expect, beforeEach } from "vitest";
import { loadTestPage, testPageSnapshot } from "@/helpers/TestPageSnapshot";
import App from "../App.vue";
import { filteredModel, model, singlePageModel } from "./model";

describe("activity-log page", () => {
  test("renders the activity log page snapshot", () => {
    testPageSnapshot(App, model);
  });

  test("renders the single-page view snapshot", () => {
    testPageSnapshot(App, singlePageModel);
  });

  describe("table content", () => {
    let wrapper: ReturnType<typeof loadTestPage>;

    beforeEach(() => {
      wrapper = loadTestPage(App, model);
    });

    test("renders the activity log table", () => {
      const table = wrapper.find("#activity-log-table");
      expect(table.exists()).toBe(true);
    });

    test("shows all entries", () => {
      const rows = wrapper.findAll("tbody tr");
      expect(rows.length).toBe(model.entries.length);
    });

    test("shows entry data", () => {
      expect(wrapper.text()).toContain("alice");
      expect(wrapper.text()).toContain("Login");
      expect(wrapper.text()).toContain("bob");
      expect(wrapper.text()).toContain("EditSong");
    });

    test("shows no user placeholder for null userName", () => {
      expect(wrapper.text()).toContain("no user");
    });
  });

  describe("pagination", () => {
    test("shows pagination when totalPages > 1", () => {
      const wrapper = loadTestPage(App, model);
      expect(wrapper.find("ul.pagination").exists()).toBe(true);
    });

    test("shows correct page numbers in nav", () => {
      const wrapper = loadTestPage(App, model);
      const pagination = wrapper.find("ul.pagination");
      expect(pagination.text()).toContain("1");
      expect(pagination.text()).toContain("5");
    });

    test("no pagination shown when totalPages is 1", () => {
      const wrapper = loadTestPage(App, singlePageModel);
      expect(wrapper.find("ul.pagination").exists()).toBe(false);
    });
  });

  describe("filters", () => {
    test("renders the filtered view snapshot", () => {
      testPageSnapshot(App, filteredModel);
    });

    test("offers every action type plus All", () => {
      const wrapper = loadTestPage(App, model);
      const options = wrapper.findAll("#filter-type option").map((o) => o.text());
      expect(options).toEqual(["All actions", "AnonymousSearch", "EditSong", "Login"]);
    });

    test("keeps an unlisted current action type in the dropdown", () => {
      const wrapper = loadTestPage(App, { ...filteredModel, actionType: "NewAction" });
      const options = wrapper.findAll("#filter-type option").map((o) => o.text());
      expect(options).toEqual(["All actions", "AnonymousSearch", "EditSong", "Login", "NewAction"]);
      const select = wrapper.find("#filter-type").element as HTMLSelectElement;
      expect(select.value).toBe("NewAction");
    });

    test("shows an empty-state message when nothing matches", () => {
      const wrapper = loadTestPage(App, {
        ...filteredModel,
        entries: [],
        page: 1,
        totalPages: 0,
        totalCount: 0,
      });
      expect(wrapper.text()).toContain("No entries match these filters.");
    });

    test("no Clear button when unfiltered", () => {
      const wrapper = loadTestPage(App, model);
      expect(wrapper.find("#activity-log-filters").text()).not.toContain("Clear");
    });

    test("prefills the current filters and offers Clear", () => {
      const wrapper = loadTestPage(App, filteredModel);
      const select = wrapper.find("#filter-type").element as HTMLSelectElement;
      const input = wrapper.find("#filter-user").element as HTMLInputElement;
      expect(select.value).toBe("EditSong");
      expect(input.value).toBe("bob");
      expect(wrapper.find("#activity-log-filters").text()).toContain("Clear");
      expect(wrapper.text()).toContain("201 entries");
    });

    test("page links keep the filters", async () => {
      const wrapper = loadTestPage(App, filteredModel);
      const pagination = wrapper.find("ul.pagination");
      const page3 = pagination.findAll("button, a").find((b) => b.text() === "3");
      expect(page3).toBeDefined();
      const assigned: string[] = [];
      const original = window.location;
      Object.defineProperty(window, "location", {
        configurable: true,
        value: {
          set href(v: string) {
            assigned.push(v);
          },
        },
      });
      try {
        await page3!.trigger("click");
        expect(assigned).toEqual(["/ActivityLog/Index?page=3&type=EditSong&user=bob"]);
      } finally {
        Object.defineProperty(window, "location", { configurable: true, value: original });
      }
    });
  });
});
