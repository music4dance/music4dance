import { afterEach, describe, expect, test, vi } from "vitest";
import { safeLocalStorage, safeSessionStorage } from "../SafeStorage";

describe("SafeStorage", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    sessionStorage.clear();
    localStorage.clear();
  });

  test.each([
    ["session", safeSessionStorage, () => sessionStorage],
    ["local", safeLocalStorage, () => localStorage],
  ])("passes through to %s storage", (_, safe, real) => {
    safe.setItem("k", "v");
    expect(real().getItem("k")).toBe("v");
    expect(safe.getItem("k")).toBe("v");
    safe.removeItem("k");
    expect(real().getItem("k")).toBeNull();
  });

  test("reads null and ignores writes when the storage methods throw", () => {
    const blocked = () => {
      throw new DOMException("blocked", "SecurityError");
    };
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(blocked);
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(blocked);
    vi.spyOn(Storage.prototype, "removeItem").mockImplementation(blocked);

    expect(safeSessionStorage.getItem("k")).toBeNull();
    expect(() => safeSessionStorage.setItem("k", "v")).not.toThrow();
    expect(() => safeLocalStorage.removeItem("k")).not.toThrow();
  });

  test("copes with a browser that throws on the storage property itself", () => {
    vi.spyOn(window, "sessionStorage", "get").mockImplementation(() => {
      throw new DOMException("blocked", "SecurityError");
    });

    expect(safeSessionStorage.getItem("k")).toBeNull();
    expect(() => safeSessionStorage.setItem("k", "v")).not.toThrow();
  });
});
