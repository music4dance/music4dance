import { beforeAll, describe, expect, test } from "vitest";
import { loadTestDances } from "@/helpers/LoadTestDances";
import { loadDancesFromString } from "@/helpers/DanceLoader";
import { UserFilter } from "../UserFilter";
import { UserQuery } from "../UserQuery";
import { SongFilter } from "../SongFilter";
import cases from "./user-filter-descriptions.json";

describe("UserFilter", () => {
  beforeAll(() => {
    window.danceDatabase = loadDancesFromString(loadTestDances());
  });

  test.each(["-me|h", "+me|l", "+dwgray|a", "+dwgray|d", "-dwgray|x", "+dwgray|", "null"])(
    "keeps the legacy cell %s unchanged",
    (cell) => {
      const filter = new UserFilter(cell);
      expect(filter.query).toEqual(cell);
      expect(filter.clauses).toHaveLength(1);
      expect(filter.first.query).toEqual(new UserQuery(cell).query);
    },
  );

  test("puts list clauses first", () => {
    const filter = new UserFilter("+user1|d:SLS;-me|l;+user2|t:Holiday:Other");
    expect(filter.query).toEqual("-me|l;+user1|d:SLS;+user2|t:Holiday:Other");
    expect(filter.activityCount).toEqual(2);
    expect(filter.first.userName).toEqual("me");
  });

  test("keeps the argument's case and escapes", () => {
    const clause = UserQuery.fromParts("IG", "User2", "A;B:Other");
    expect(clause.query).toEqual("+user2|t:A\\;B:Other");
    expect(clause.argument).toEqual("A;B:Other");
    expect(clause.modifier).toEqual("t");
    expect(clause.parts).toEqual("IG");

    const filter = new UserFilter(`${clause.query};-me|h`);
    expect(filter.clauses).toHaveLength(2);
    expect(filter.clauses[1]!.argument).toEqual("A;B:Other");
  });

  test.each([
    "+bob|t:foo:",
    "+bob|t:a::b",
    "+bob|t:a:b:c:d",
    "+bob|t:-foo",
    "+bob|t:a|b",
    "+bob|t",
  ])("ignores the tag clause %s, which has no usable tag", (clause) => {
    const filter = new UserFilter(`${clause};-me|h`);
    expect(filter.query).toEqual("-me|h");
    expect(filter.ignored).toHaveLength(1);
  });

  test("splits on unescaped semicolons only", () => {
    const filter = new UserFilter("+a|t:x\\;y:Other;+b|a");
    expect(filter.clauses.map((c) => c.query)).toEqual(["+a|t:x\\;y:Other", "+b|a"]);
    expect(filter.clauses[0]!.argument).toEqual("x;y:Other");
  });

  test("drops a trailing backslash from an argument", () => {
    expect(UserQuery.escapeArgument("foo\\")).toEqual("foo");
    expect(UserQuery.escapeArgument("a\\b")).toEqual("a\\\\b");
  });

  test("ignores clauses past the limits", () => {
    const filter = new UserFilter("-me|h;+me|l;-u1|l;+a|a;+b|a;+c|a;+d|a;+e|a");
    expect(filter.clauses).toHaveLength(6);
    expect(filter.ignored.map((c) => c.query)).toEqual(["-u1|l", "+e|a"]);
  });

  test("is default only for nothing or hide my blocked list", () => {
    expect(new UserFilter("").isDefault("dwgray")).toBe(true);
    expect(new UserFilter("-me|h").isDefault("dwgray")).toBe(true);
    expect(new UserFilter("-me|h;-me|l").isDefault("dwgray")).toBe(false);
  });

  test.each(cases.cases as { cell: string; trivial?: boolean; description: string }[])(
    "describes $cell (trivial: $trivial)",
    ({ cell, trivial, description }) => {
      expect(new UserFilter(cell).describe(trivial ?? false)).toEqual(description);
    },
  );

  test("reads the legacy modifiers as before", () => {
    expect(new UserQuery("+dwgray|d").parts).toEqual("ID");
    expect(new UserQuery("-dwgray|x").parts).toEqual("XX");
    expect(new UserQuery("+dwgray|a").parts).toEqual("IT");
    expect(new UserQuery("+dwgray|r:Rock:Music").parts).toEqual("IR");
  });

  test("SongFilter reads the first clause and the whole cell", () => {
    const filter = new SongFilter();
    filter.user = "-me|h;+user1|d:SLS";
    expect(filter.userQuery.query).toEqual("-me|h");
    expect(filter.userFilter.clauses).toHaveLength(2);
    expect(filter.isDefault("dwgray")).toBe(false);

    filter.user = "-me|h";
    expect(filter.isDefault("dwgray")).toBe(true);
  });
});
