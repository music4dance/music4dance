import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import axios, { AxiosError, type InternalAxiosRequestConfig } from "axios";
import { MenuContext } from "../MenuContext";
import { resetAntiforgeryTokenForTests } from "@/helpers/AntiforgeryToken";

function mockLocation(pathname: string, search: string = "", hash: string = "") {
  Object.defineProperty(window, "location", {
    value: { pathname, search, hash },
    writable: true,
    configurable: true,
  });
}

describe("MenuContext.getAccountLink", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  describe("when on a non-identity page", () => {
    beforeEach(() => mockLocation("/song", "?filter=CHA"));

    it("uses the current path and search as returnUrl", () => {
      const ctx = new MenuContext({});
      expect(ctx.getAccountLink("login")).toBe(
        `/identity/account/login?returnUrl=${encodeURIComponent("/song?filter=CHA")}`,
      );
    });

    it("works without a query string", () => {
      mockLocation("/home/contribute");
      const ctx = new MenuContext({});
      expect(ctx.getAccountLink("register")).toBe(
        `/identity/account/register?returnUrl=${encodeURIComponent("/home/contribute")}`,
      );
    });
  });

  describe("when on a page with a search", () => {
    it("keeps all of it in one value", () => {
      const search = "?filter=v2-Index-CHA--Rock%20%26%20Roll%2Bcaf%C3%A9&page=2";
      mockLocation("/song/filtersearch", search, "#top");
      const link = new MenuContext({}).getAccountLink("login");
      expect(new URLSearchParams(link.split("?")[1]).get("returnUrl")).toBe(
        `/song/filtersearch${search}#top`,
      );
      expect(link).not.toContain("&");
    });
  });

  describe("when already on an identity page", () => {
    it("passes through the existing returnUrl, not the identity page URL", () => {
      mockLocation("/identity/account/login", "?returnUrl=%2Fsong");
      const ctx = new MenuContext({});
      expect(ctx.getAccountLink("register")).toBe(
        `/identity/account/register?returnUrl=${encodeURIComponent("/song")}`,
      );
    });

    it("uses / if no returnUrl is present on the identity page", () => {
      mockLocation("/identity/account/register", "");
      const ctx = new MenuContext({});
      expect(ctx.getAccountLink("login")).toBe(
        `/identity/account/login?returnUrl=${encodeURIComponent("/")}`,
      );
    });

    it("falls back to / if the extracted returnUrl is itself an auth page", () => {
      // e.g. login?returnUrl=/identity/account/register — no real destination, don't chain
      mockLocation("/identity/account/login", "?returnUrl=%2Fidentity%2Faccount%2Fregister");
      const ctx = new MenuContext({});
      expect(ctx.getAccountLink("register")).toBe(
        `/identity/account/register?returnUrl=${encodeURIComponent("/")}`,
      );
    });

    it("does not chain returnUrls when switching between login and register", () => {
      // On the login page with a real returnUrl — simulates clicking "register" from here
      mockLocation("/identity/account/login", "?returnUrl=%2Fsong");
      const ctx = new MenuContext({});
      const link = ctx.getAccountLink("register");
      // returnUrl should be /song, not the full login page URL
      expect(link).toBe(`/identity/account/register?returnUrl=${encodeURIComponent("/song")}`);
      // The returnUrl param should appear exactly once
      const returnUrlCount = (link.match(/returnUrl/g) ?? []).length;
      expect(returnUrlCount).toBe(1);
    });

    it("is case-insensitive for /Identity/ path detection", () => {
      mockLocation("/Identity/Account/Login", "?returnUrl=%2Fsong");
      const ctx = new MenuContext({});
      const link = ctx.getAccountLink("register");
      expect(link).toBe(`/identity/account/register?returnUrl=${encodeURIComponent("/song")}`);
    });

    it("preserves query string on the destination when passing through returnUrl", () => {
      // Arrived at login with returnUrl=/song?filter=CHA — clicking register should keep that intact
      mockLocation("/identity/account/login", "?returnUrl=%2Fsong%3Ffilter%3DCHA");
      const ctx = new MenuContext({});
      expect(ctx.getAccountLink("register")).toBe(
        `/identity/account/register?returnUrl=${encodeURIComponent("/song?filter=CHA")}`,
      );
    });
  });
});

describe("MenuContext.axiosXsrf", () => {
  beforeEach(() => {
    sessionStorage.clear();
    resetAntiforgeryTokenForTests();
  });
  afterEach(() => vi.restoreAllMocks());

  // Runs a request through the instance's interceptors and returns the headers it would send.
  async function sentHeaders(ctx: MenuContext): Promise<InternalAxiosRequestConfig["headers"]> {
    let captured: InternalAxiosRequestConfig | undefined;
    await ctx.axiosXsrf.get("/api/suggestion/wal", {
      adapter: async (config) => {
        captured = config;
        return { data: {}, status: 200, statusText: "OK", headers: {}, config };
      },
    });
    return captured!.headers;
  }

  it("sends the page's token", async () => {
    const get = vi.spyOn(axios, "get");

    const headers = await sentHeaders(new MenuContext({ xsrfToken: "page-token" }));

    expect(headers.get("RequestVerificationToken")).toBe("page-token");
    expect(get).not.toHaveBeenCalled();
  });

  it("fetches a token first on an anonymous page", async () => {
    vi.spyOn(axios, "get").mockResolvedValue({ data: { token: "fetched-token" } });

    const headers = await sentHeaders(new MenuContext({ xsrfToken: "" }));

    expect(headers.get("RequestVerificationToken")).toBe("fetched-token");
  });

  it("still sends the request when no token can be fetched", async () => {
    vi.spyOn(axios, "get").mockRejectedValue(new Error("offline"));

    const headers = await sentHeaders(new MenuContext({ xsrfToken: "" }));

    expect(headers.get("RequestVerificationToken")).toBeUndefined();
  });

  // An adapter that answers each request with the next status in turn, recording the token sent.
  function scripted(statuses: number[], marked = true) {
    const sent: (string | undefined)[] = [];
    const adapter = async (config: InternalAxiosRequestConfig) => {
      sent.push(config.headers.get("RequestVerificationToken") as string | undefined);
      const status = statuses[sent.length - 1] ?? 200;
      const response = {
        data: {},
        status,
        statusText: "",
        headers: status === 400 && marked ? { "x-antiforgery-failed": "1" } : {},
        config,
      };
      if (status >= 400) {
        throw new AxiosError("failed", "ERR_BAD_REQUEST", config, undefined, response);
      }
      return response;
    };
    return { sent, adapter };
  }

  it("retries once with a fresh token when the server rejects the token", async () => {
    const get = vi.spyOn(axios, "get").mockResolvedValue({ data: { token: "fresh" } });
    const { sent, adapter } = scripted([400, 200]);

    const response = await new MenuContext({ xsrfToken: "page-token" }).axiosXsrf.get(
      "/api/search?search=waltz",
      { adapter },
    );

    expect(response.status).toBe(200);
    expect(sent).toEqual(["page-token", "fresh"]);
    expect(get).toHaveBeenCalledTimes(1);
  });

  it("gives up after one retry", async () => {
    vi.spyOn(axios, "get").mockResolvedValue({ data: { token: "fresh" } });
    const { sent, adapter } = scripted([400, 400]);

    await expect(
      new MenuContext({ xsrfToken: "page-token" }).axiosXsrf.get("/api/song/", { adapter }),
    ).rejects.toThrow("failed");
    expect(sent).toHaveLength(2);
  });

  it("doesn't retry a 400 the server didn't mark as an antiforgery failure", async () => {
    const get = vi.spyOn(axios, "get");
    const { sent, adapter } = scripted([400], false);

    await expect(
      new MenuContext({ xsrfToken: "page-token" }).axiosXsrf.get("/api/song/", { adapter }),
    ).rejects.toThrow("failed");
    expect(sent).toHaveLength(1);
    expect(get).not.toHaveBeenCalled();
  });

  it("reuses a token another request already refreshed instead of fetching again", async () => {
    const get = vi.spyOn(axios, "get").mockResolvedValue({ data: { token: "fresh" } });
    const ctx = new MenuContext({ xsrfToken: "page-token" });
    // The second request goes out with the page's token, but its rejection arrives only after
    // the first request has already refreshed the token and succeeded.
    let release!: () => void;
    const held = new Promise<void>((resolve) => (release = resolve));
    const slow = scripted([400, 200]);
    const slowAdapter = async (config: InternalAxiosRequestConfig) => {
      if (slow.sent.length === 0) {
        await held;
      }
      return slow.adapter(config);
    };
    const fast = scripted([400, 200]);

    const pendingSlow = ctx.axiosXsrf.get("/api/song/", { adapter: slowAdapter });
    await ctx.axiosXsrf.get("/api/search?search=waltz", { adapter: fast.adapter });
    release();
    await pendingSlow;

    expect(fast.sent).toEqual(["page-token", "fresh"]);
    expect(slow.sent).toEqual(["page-token", "fresh"]);
    expect(get).toHaveBeenCalledTimes(1);
  });
});
