import { afterEach, beforeAll, beforeEach, describe, expect, test, vi } from "vitest";
import { loadTestPage } from "@/helpers/TestPageSnapshot";
import { mockResizObserver } from "@/helpers/TestHelpers";
import { MenuContext } from "@/models/MenuContext";
import { SongFilter } from "@/models/SongFilter";
import { UserFilter } from "@/models/UserFilter";
import App from "../App.vue";

// The "By User" lists and the user activity rows (see architecture/search/song-filter.md)

const context = vi.hoisted(() => ({ current: undefined as unknown }));

vi.mock("@/helpers/GetMenuContext", () => ({
  getMenuContext: () => context.current,
}));

function signedIn(premium: boolean): MenuContext {
  return new MenuContext({
    userName: "dwgray",
    roles: premium ? ["premium"] : [],
  });
}

function openWith(user?: string, dances?: string): void {
  const filter = new SongFilter();
  filter.action = "advanced";
  filter.user = user;
  filter.dances = dances;
  Object.defineProperty(window, "location", {
    configurable: true,
    enumerable: true,
    value: new URL(`https://localhost:5001/song/advancedsearchform?filter=${filter.encodedQuery}`),
  });
}

function checked(wrapper: ReturnType<typeof loadTestPage>, id: string): boolean {
  return (wrapper.find(id).element as HTMLInputElement).checked;
}

function lastFilter(replaceSpy: ReturnType<typeof vi.spyOn>): SongFilter {
  const lastCall = replaceSpy.mock.calls.at(-1)!;
  const url = new URL(String(lastCall[2]), "https://localhost:5001");
  return SongFilter.buildFilter(url.searchParams.get("filter")!);
}

describe("Advanced Search by user", () => {
  const originalWindowLocation = window.location;
  let replaceSpy: ReturnType<typeof vi.spyOn>;

  beforeAll(() => {
    mockResizObserver();
  });

  beforeEach(() => {
    context.current = signedIn(true);
    replaceSpy = vi.spyOn(window.history, "replaceState");
  });

  afterEach(() => {
    replaceSpy.mockRestore();
    Object.defineProperty(window, "location", {
      configurable: true,
      enumerable: true,
      value: originalWindowLocation,
    });
  });

  test("starts a signed-in user on the site default, hiding their blocked list", () => {
    openWith();
    loadTestPage(App);
    expect(lastFilter(replaceSpy).user).toBe("-me|h");
  });

  test("loads the example filter into lists and rows and writes it back unchanged", () => {
    const cell = "-me|l;+user1|d:SLS;+user2|t:Holiday:Other";
    openWith(cell);

    const wrapper = loadTestPage(App);

    expect(checked(wrapper, "#lists-favorites")).toBe(false);
    expect(checked(wrapper, "#lists-unmarked")).toBe(true);
    expect(checked(wrapper, "#lists-blocked")).toBe(true);
    expect(wrapper.findAll(".activity-row")).toHaveLength(2);
    expect(lastFilter(replaceSpy).user).toBe(cell);
    expect(wrapper.text()).toContain(
      "All songs except those in my favorites, including songs user1 voted for Salsa and that user2 tagged Holiday",
    );
  });

  test("builds the example filter from the lists and rows", async () => {
    openWith();
    const wrapper = loadTestPage(App);

    await wrapper.find("#lists-favorites").setValue(false);
    await wrapper.find("#lists-blocked").setValue(true);
    await wrapper.find("#add-activity").trigger("click");
    await wrapper.find("#add-activity").trigger("click");

    const rows = wrapper.findAll(".activity-row");
    await rows[0]!.find(".activity-whose").setValue("other");
    await rows[1]!.find(".activity-whose").setValue("other");
    await rows[0]!.find(".activity-user").setValue("user1");
    await rows[1]!.find(".activity-user").setValue("user2");
    await rows[1]!.find(".activity-action").setValue("a");

    // A vote row needs a dance before it writes anything
    expect(lastFilter(replaceSpy).user).toBe("-me|l;+user2|a");
    expect(rows[0]!.find(".activity-problem").exists()).toBe(true);
  });

  test("starts the first activity row with the dances already chosen", async () => {
    openWith(undefined, "SWZ,FXT");
    const wrapper = loadTestPage(App);

    await wrapper.find("#add-activity").trigger("click");
    await wrapper.find("#add-activity").trigger("click");

    expect(lastFilter(replaceSpy).user).toBe("-me|h;+me|d:SWZ,FXT");
    expect(wrapper.findAll(".activity-row")[1]!.find(".activity-problem").exists()).toBe(true);
  });

  test("finds only songs in neither list", async () => {
    openWith();
    const wrapper = loadTestPage(App);

    await wrapper.find("#lists-favorites").setValue(false);

    expect(lastFilter(replaceSpy).user).toBe("-me|l;-me|h");
  });

  test("keeps the last searchable choice while favorites and blocked are checked alone", async () => {
    openWith();
    const wrapper = loadTestPage(App);

    await wrapper.find("#lists-blocked").setValue(true);
    await wrapper.find("#lists-unmarked").setValue(false);

    expect(wrapper.find("#lists-problem").exists()).toBe(true);
    expect(lastFilter(replaceSpy).user ?? "").toBe("");

    await wrapper.find("#lists-blocked").setValue(false);

    expect(wrapper.find("#lists-problem").exists()).toBe(false);
    expect(lastFilter(replaceSpy).user).toBe("+me|l");
  });

  test("shows a list set that keeps nothing read-only and keeps it", async () => {
    openWith("+me|l;+me|h");
    const wrapper = loadTestPage(App);

    expect(wrapper.findAll(".fixed-clause").map((c) => c.text())).toEqual([
      "Including songs in my favorites",
      "Including songs in my blocked list",
    ]);
    expect(checked(wrapper, "#lists-favorites")).toBe(true);
    expect(checked(wrapper, "#lists-blocked")).toBe(true);
    expect(lastFilter(replaceSpy).user).toBe("+me|l;+me|h");

    await wrapper.findAll(".fixed-remove")[1]!.trigger("click");

    expect(lastFilter(replaceSpy).user).toBe("+me|l");
  });

  test("keeps another user's list clauses read-only next to the checkboxes", () => {
    openWith("+me|l;-charlie|h");
    const wrapper = loadTestPage(App);

    expect(wrapper.find(".fixed-clause").text()).toBe("Excluding songs in charlie's blocked list");
    expect(checked(wrapper, "#lists-unmarked")).toBe(false);
    expect(lastFilter(replaceSpy).user).toBe("+me|l;-charlie|h");
  });

  test("drops clauses past the limit with a note", () => {
    openWith("+u1|a;+u2|a;+u3|a;+u4|a;+u5|a;+u6|a");
    const wrapper = loadTestPage(App);

    expect(wrapper.find("#user-dropped").text()).toContain("2 parts");
    expect(wrapper.findAll(".activity-row")).toHaveLength(4);
    expect(lastFilter(replaceSpy).user).toBe("+u1|a;+u2|a;+u3|a;+u4|a");
  });

  test("shows an anonymized user as Anonymous and doesn't let it be edited", () => {
    const guid = "0f1e2d3c-4b5a-4978-8796-a5b4c3d2e1f0";
    openWith(`+${guid}|l;+${guid}|a`);
    const wrapper = loadTestPage(App);

    const lists = wrapper.find("#user");
    expect((lists.element as HTMLInputElement).value).toBe("Anonymous");
    expect(lists.attributes("disabled")).toBeDefined();
    expect(wrapper.find("#lists-group").text()).toContain("in Anonymous's favorites");
    expect(wrapper.find("#lists-group").text()).not.toContain(guid);
    expect(wrapper.find(".activity-user").attributes("disabled")).toBeDefined();
    expect(lastFilter(replaceSpy).user).toBe(`+${guid}|l;+${guid}|a`);
  });

  test("writes nothing for a vote row with no dances, and says so", async () => {
    openWith();
    const wrapper = loadTestPage(App);
    await wrapper.find("#add-activity").trigger("click");

    expect(wrapper.find(".activity-problem").text()).toBe("Choose at least one dance");
    expect(lastFilter(replaceSpy).user).toBe("-me|h");
  });

  test("keeps a legacy vote clause read-only when there are no dances to fill in", () => {
    openWith("+me|d");
    const wrapper = loadTestPage(App);

    expect(wrapper.findAll(".activity-row")).toHaveLength(0);
    expect(wrapper.find(".fixed-clause").text()).toBe("Including songs I voted for");
    expect(lastFilter(replaceSpy).user).toBe("+me|d");
  });

  test("shows a name box only for another user", async () => {
    openWith();
    const wrapper = loadTestPage(App);
    await wrapper.find("#add-activity").trigger("click");

    expect((wrapper.find("#lists-whose").element as HTMLSelectElement).value).toBe("me");
    expect(wrapper.find("#user").exists()).toBe(false);
    expect(wrapper.find(".activity-user").exists()).toBe(false);
    expect(wrapper.find("#lists-group").text()).toContain("in my favorites");

    await wrapper.find("#lists-whose").setValue("other");

    expect(wrapper.find("#user").exists()).toBe(true);
    expect(wrapper.find("#lists-group").text()).toContain("in their favorites");
    expect(wrapper.find("#lists-favorites").attributes("disabled")).toBeDefined();
  });

  test("switches between me and another user, keeping the other user's name", async () => {
    openWith("+charlie|l;+user1|a");
    const wrapper = loadTestPage(App);

    expect((wrapper.find("#lists-whose").element as HTMLSelectElement).value).toBe("other");
    expect((wrapper.find("#user").element as HTMLInputElement).value).toBe("charlie");

    await wrapper.find("#lists-whose").setValue("me");
    await wrapper.find(".activity-whose").setValue("me");

    expect(lastFilter(replaceSpy).user).toBe("+me|l;+me|a");
    expect(wrapper.find("#user").exists()).toBe(false);
    expect(wrapper.find(".activity-user").exists()).toBe(false);

    await wrapper.find("#lists-whose").setValue("other");

    expect(lastFilter(replaceSpy).user).toBe("+charlie|l;+me|a");
  });

  test("turns a legacy vote clause into a row with the filter's dances", () => {
    openWith("+me|d", "SLS,RMB");
    const wrapper = loadTestPage(App);

    expect(wrapper.findAll(".activity-row")).toHaveLength(1);
    expect(lastFilter(replaceSpy).user).toBe("+me|d:SLS,RMB");
  });

  test("loads a tag on a dance into its row and writes it back", () => {
    openWith("+me|t:Flop:Other:CHA,RMB");
    const wrapper = loadTestPage(App);

    expect(wrapper.findAll(".activity-row")).toHaveLength(1);
    expect(wrapper.find(".activity-tag-dances").exists()).toBe(true);
    expect(wrapper.find(".activity-problem").exists()).toBe(false);
    expect(lastFilter(replaceSpy).user).toBe("+me|t:Flop:Other:CHA,RMB");
  });

  test("doesn't carry a vote row's dances over when it becomes a tag row", async () => {
    openWith(undefined, "SWZ");
    const wrapper = loadTestPage(App);
    await wrapper.find("#add-activity").trigger("click");

    expect(wrapper.find(".activity-row .badge").text()).toContain("Slow Waltz");
    await wrapper.find(".activity-action").setValue("t");

    // The chosen dances show as badges; the dropdown lists every dance either way
    expect(wrapper.find(".activity-tag-dances .badge").exists()).toBe(false);
    expect(wrapper.find(".activity-problem").text()).toBe("Choose a tag");
  });

  test("keeps a tag clause for the song only read-only", () => {
    openWith("+me|t:Flop:Other:^");
    const wrapper = loadTestPage(App);

    expect(wrapper.findAll(".activity-row")).toHaveLength(0);
    expect(wrapper.find(".fixed-clause").text()).toBe(
      "Including songs I tagged Flop on the song itself",
    );
    expect(lastFilter(replaceSpy).user).toBe("+me|t:Flop:Other:^");
  });

  test("says a musical genre tag can't be on a dance", async () => {
    openWith("+me|t:Rock:Music");
    const wrapper = loadTestPage(App);
    await wrapper
      .find(".activity-tag-dances")
      .findComponent({ name: "DanceSelector" })
      .vm.$emit("update:modelValue", ["CHA"]);

    expect(wrapper.find(".activity-problem").text()).toBe(
      "Musical genre tags go on the song, not a dance",
    );
  });

  test("offers at most four rows", async () => {
    openWith();
    const wrapper = loadTestPage(App);

    for (let i = 0; i < UserFilter.MaxActivityClauses + 1; i++) {
      await wrapper.find("#add-activity").trigger("click");
    }

    expect(wrapper.findAll(".activity-row")).toHaveLength(UserFilter.MaxActivityClauses);
    expect(wrapper.find("#add-activity").attributes("disabled")).toBeDefined();
  });

  test("drops a removed row from the filter", async () => {
    openWith("+user1|a;+user2|a");
    const wrapper = loadTestPage(App);

    await wrapper.findAll(".activity-remove")[0]!.trigger("click");

    expect(lastFilter(replaceSpy).user).toBe("+user2|a");
  });

  test("points a non-premium user at premium once they have a row", async () => {
    context.current = signedIn(false);
    openWith();
    const wrapper = loadTestPage(App);
    expect(wrapper.text()).not.toContain("More than one activity is");

    await wrapper.find("#add-activity").trigger("click");

    expect(wrapper.text()).toContain("More than one activity is");

    await wrapper.find("#add-activity").trigger("click");

    expect(wrapper.find("#activity-premium").text()).toContain("remove all but one to search");
  });

  test("asks an anonymous visitor to sign in in place of the rows, keeping a loaded cell", () => {
    context.current = new MenuContext();
    openWith("+user1|a");
    const wrapper = loadTestPage(App);

    expect(wrapper.find("#activity-sign-in").exists()).toBe(true);
    expect(wrapper.find("#add-activity").exists()).toBe(false);
    expect(wrapper.find("#lists-whose").exists()).toBe(false);
    expect(wrapper.find("#user").exists()).toBe(true);
    expect(wrapper.find(".fixed-clause").text()).toBe("Including songs user1 edited");
    expect(wrapper.find("#fixed-note").text()).toContain("Sign in to change these");
    expect(wrapper.find("#fixed-note").text()).not.toContain('say "I"');
    expect(wrapper.find("#activity-premium").exists()).toBe(false);
    expect(lastFilter(replaceSpy).user).toBe("+user1|a");
  });

  test("lets an anonymous visitor remove a clause they can't see in rows", async () => {
    context.current = new MenuContext();
    openWith("+dwgray|d:SLS;+me|a");
    const wrapper = loadTestPage(App);

    expect(wrapper.find("#fixed-note").text()).toContain(
      'The ones that say "I" need you to sign in',
    );

    await wrapper.findAll(".fixed-remove")[0]!.trigger("click");

    expect(lastFilter(replaceSpy).user).toBe("+me|a");
  });
});
