import { describe, expect, test } from "vitest";
import { UserFilter } from "@/models/UserFilter";
import { buildUserCell, listsExpressible, listsFromFilter, type UserLists } from "../userCell";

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
