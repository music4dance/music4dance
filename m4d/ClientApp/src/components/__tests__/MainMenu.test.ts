import { mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, test, vi } from "vitest";
import { MenuContext, SITE_ADMIN_ROLE } from "@/models/MenuContext";
import { adminNav, getAdminSection } from "@/config/adminNav";
import MainMenu from "../MainMenu.vue";
import { mockResizObserver } from "@/helpers/TestHelpers";
import { BApp } from "bootstrap-vue-next";
import { h } from "vue";

describe("MainMenu.vue", () => {
  test("Renders MainMenu for an anonymous user", () => {
    mockResizObserver();
    const context = new MenuContext();

    const AppWrapper = {
      name: "AppWrapper",
      render() {
        return h(BApp, null, { default: () => h(MainMenu, { context }) });
      },
    };

    const wrapper = mount(AppWrapper, {
      props: { context },
    });
    expect(wrapper.html()).toMatchSnapshot();
  });

  test.each([
    [true, true],
    [false, false],
  ])("Artists menu item follows the ArtistIndex flag (%s)", (artistIndex, expected) => {
    mockResizObserver();
    const context = new MenuContext();
    context.artistIndex = artistIndex;

    const AppWrapper = {
      name: "AppWrapper",
      render() {
        return h(BApp, null, { default: () => h(MainMenu, { context }) });
      },
    };

    const wrapper = mount(AppWrapper, { props: { context } });
    const artists = wrapper.findAll('a[href="/song/artists"]');
    expect(artists.length > 0).toBe(expected);
  });

  describe("Admin menu", () => {
    const mountMenu = (roles: string[]) => {
      mockResizObserver();
      const context = new MenuContext({ userName: "admin", roles });
      const AppWrapper = {
        name: "AppWrapper",
        render() {
          return h(BApp, null, { default: () => h(MainMenu, { context }) });
        },
      };
      return mount(AppWrapper, { attachTo: document.body });
    };

    const itemHrefs = (wrapper: ReturnType<typeof mountMenu>) =>
      wrapper.findAll("#admin-menu-menu .admin-menu-item a").map((a) => a.attributes("href"));

    beforeEach(() => {
      sessionStorage.clear();
      window.history.replaceState(null, "", "/");
    });

    afterEach(() => {
      document.body.innerHTML = "";
    });

    test("is hidden from a user who isn't a site admin", () => {
      const wrapper = mountMenu(["canTag"]);
      expect(wrapper.find("#admin-menu").exists()).toBe(false);
    });

    test("starts with every section closed off an admin page", () => {
      const wrapper = mountMenu([SITE_ADMIN_ROLE]);
      expect(wrapper.find('#admin-menu-menu a[href="/Admin"]').exists()).toBe(true);
      expect(wrapper.findAll("#admin-menu-menu .admin-menu-section")).toHaveLength(adminNav.length);
      expect(itemHrefs(wrapper)).toEqual([]);
    });

    test("renders every admin page, one section at a time", async () => {
      const wrapper = mountMenu([SITE_ADMIN_ROLE]);

      for (const section of adminNav) {
        await wrapper.find(`#admin-section-${section.key}`).trigger("click");
        expect(wrapper.find(`#admin-section-${section.key}`).attributes("aria-expanded")).toBe(
          "true",
        );
        expect(itemHrefs(wrapper)).toEqual(section.items.map((i) => i.href));
      }
    });

    test("a second click closes the section", async () => {
      const wrapper = mountMenu([SITE_ADMIN_ROLE]);
      const header = wrapper.find("#admin-section-diagnostics");
      await header.trigger("click");
      await header.trigger("click");
      expect(itemHrefs(wrapper)).toEqual([]);
      expect(sessionStorage.getItem("admin-menu-section")).toBeNull();
    });

    test("opens the section of the page you're on", () => {
      window.history.replaceState(null, "", "/admin/rankedsearch?key=x");
      sessionStorage.setItem("admin-menu-section", "users");
      const wrapper = mountMenu([SITE_ADMIN_ROLE]);
      expect(itemHrefs(wrapper)).toEqual(getAdminSection("diagnostics").items.map((i) => i.href));
    });

    test("still works when the browser blocks storage", async () => {
      const blocked = () => {
        throw new DOMException("blocked", "SecurityError");
      };
      const spies = [
        vi.spyOn(window, "sessionStorage", "get").mockImplementation(blocked),
        vi.spyOn(window, "localStorage", "get").mockImplementation(blocked),
      ];
      try {
        const wrapper = mountMenu([SITE_ADMIN_ROLE]);
        await wrapper.find("#admin-section-diagnostics").trigger("click");
        expect(itemHrefs(wrapper)).toEqual(getAdminSection("diagnostics").items.map((i) => i.href));
      } finally {
        spies.forEach((s) => s.mockRestore());
      }
    });

    test("remembers the last section opened", async () => {
      const first = mountMenu([SITE_ADMIN_ROLE]);
      await first.find("#admin-section-partner-api").trigger("click");
      first.unmount();

      const second = mountMenu([SITE_ADMIN_ROLE]);
      expect(itemHrefs(second)).toEqual(getAdminSection("partner-api").items.map((i) => i.href));
    });
  });
});
