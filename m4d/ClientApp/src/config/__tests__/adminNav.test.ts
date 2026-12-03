import { describe, expect, test } from "vitest";
import { adminNav, adminNavPath, adminTrail, findAdminSection, getAdminSection } from "../adminNav";

const allItems = adminNav.flatMap((s) => s.items);

describe("adminNav", () => {
  test("every section has a unique key and title, and at least one page", () => {
    expect(new Set(adminNav.map((s) => s.key)).size).toBe(adminNav.length);
    expect(new Set(adminNav.map((s) => s.title)).size).toBe(adminNav.length);
    adminNav.forEach((s) => expect(s.items.length).toBeGreaterThan(0));
  });

  test("every page appears once", () => {
    const paths = allItems.map((i) => adminNavPath(i.href));
    const duplicates = paths.filter((p, i) => paths.indexOf(p) !== i);
    expect(duplicates).toEqual([]);
  });

  test("every page is a site-relative link with a title and a description", () => {
    allItems.forEach((i) => {
      expect(i.href).toMatch(/^\/[A-Za-z]/);
      expect(i.title.trim().length).toBeGreaterThan(0);
      expect(i.description?.trim().length ?? 0).toBeGreaterThan(0);
    });
  });

  test.each([
    ["/Admin/Diagnostics", "diagnostics"],
    ["/admin/diagnostics/", "diagnostics"],
    ["/Admin/Http4xx", "diagnostics"],
    ["/sharedids", "songs"],
    ["/PartnerKeys/Clients", "partner-api"],
  ])("finds the section of %s", (path, key) => {
    expect(findAdminSection(path)?.key).toBe(key);
  });

  test.each(["/Admin", "/song", "/Song/FilterSearch", "/Searches", "/PartnerKeys"])(
    "finds no section for %s, which isn't an admin-only page",
    (path) => {
      expect(findAdminSection(path)).toBeUndefined();
    },
  );

  test("builds the Home > Admin > Section > Page trail", () => {
    expect(adminTrail("diagnostics", "Ranked Search")).toEqual([
      { text: "music4dance", href: "/" },
      { text: "Administration", href: "/Admin" },
      { text: "Diagnostics", href: "/Admin#diagnostics" },
      { text: "Ranked Search", active: true },
    ]);
  });

  test("rejects an unknown section", () => {
    expect(() => getAdminSection("nope")).toThrow();
  });
});
