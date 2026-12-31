import { describe, expect, test } from "vitest";
import { UserFilter } from "@/models/UserFilter";
import { UserQuery } from "@/models/UserQuery";
import {
  buildUserCell,
  listsExpressible,
  listsFromFilter,
  loadUserCell,
  newRow,
  rowClause,
  type UserLists,
} from "../userCell";

// Every set of kinds (favorites, unmarked, blocked) that list clauses can write, and its cell
const cases: [string, Omit<UserLists, "user">][] = [
  ["", { favorites: true, unmarked: true, blocked: true }],
  ["-me|h", { favorites: true, unmarked: true, blocked: false }],
  ["-me|l;-me|h", { favorites: false, unmarked: true, blocked: false }],
  ["+me|l", { favorites: true, unmarked: false, blocked: false }],
  ["+me|h", { favorites: false, unmarked: false, blocked: true }],
  ["-me|l", { favorites: false, unmarked: true, blocked: true }],
];

describe("userCell lists", () => {
  test.each(cases)("writes '%s'", (cell, kinds) => {
    expect(buildUserCell({ user: "me", ...kinds }, [])).toBe(cell);
  });

  // An empty cell has no user to read, so it's covered by the starting-state test below
  test.each(cases.filter(([cell]) => !!cell))("reads '%s' back", (cell, kinds) => {
    expect(listsFromFilter(new UserFilter(cell))).toEqual({ user: "me", ...kinds });
  });

  test("can't write favorites and blocked alone, or nothing", () => {
    expect(listsExpressible({ user: "me", favorites: true, unmarked: false, blocked: true })).toBe(
      false,
    );
    expect(
      listsExpressible({ user: "me", favorites: false, unmarked: false, blocked: false }),
    ).toBe(false);
  });

  test("starts a signed-in user on the site default and anyone else on everything", () => {
    expect(listsFromFilter(new UserFilter(), "me")).toEqual({
      user: "me",
      favorites: true,
      unmarked: true,
      blocked: false,
    });
    expect(listsFromFilter(new UserFilter())).toEqual({
      user: "",
      favorites: true,
      unmarked: true,
      blocked: true,
    });
  });
});

describe("userCell tags on dances", () => {
  const row = (tag: string, tagDances: string[]) =>
    rowClause(newRow("me", { action: "t", tag, tagDances }))?.query;

  test("writes the dances after the tag", () => {
    expect(row("Flop:Other", [])).toBe("+me|t:Flop:Other");
    expect(row("Flop:Other", ["cha", "RMB"])).toBe("+me|t:Flop:Other:CHA,RMB");
  });

  // Without its category, the dance would read as one
  test("gives a bare tag its category before adding dances", () => {
    expect(row("Flop", ["CHA"])).toBe("+me|t:Flop:Other:CHA");
  });

  test("reads the scope apart from the tag", () => {
    const clause = new UserQuery("+me|t:Flop:Other:CHA");

    expect(clause.argumentTag?.key).toBe("Flop:Other");
    expect(clause.argumentTag?.count).toBeFalsy();
    expect(clause.argumentTagClause?.danceIds).toEqual(["CHA"]);
  });

  // A row would refuse to write it, and the search would come out wider than the link
  test("keeps a genre tag on a dance as it was loaded", () => {
    const loaded = loadUserCell(new UserFilter("+me|t:Rock:Music:CHA"), {
      filterDances: [],
      canEditRows: true,
    });

    expect(loaded.rows).toEqual([]);
    expect(loaded.fixed.map((c) => c.query)).toEqual(["+me|t:Rock:Music:CHA"]);
  });

  test.each(["Flop:Other:", "Flop:Other:,", "Flop:Other:CHA:RMB", "^Flop:Other"])(
    "refuses '%s'",
    (argument) => {
      expect(new UserFilter(`+me|t:${argument}`).ignored).toHaveLength(1);
    },
  );
});
