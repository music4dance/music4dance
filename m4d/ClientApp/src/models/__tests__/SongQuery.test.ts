import { beforeAll, describe, expect, test } from "vitest";
import { loadTestDances } from "@/helpers/LoadTestDances";
import { loadDancesFromString } from "@/helpers/DanceLoader";
import { ConditionKinds, findConditionKind } from "../Query/ConditionKinds";
import {
  maxQueryConditions,
  maxQueryDepth,
  QueryCondition,
  QueryFormatError,
  QueryGroup,
  type GroupMode,
  type QueryNode,
} from "../Query/QueryNode";
import { parseQueryGroup } from "../Query/QueryParser";
import { QuerySort } from "../Query/QuerySort";
import { SongQuery } from "../Query/SongQuery";
import { SongQueryConverter } from "../Query/SongQueryConverter";
import { SongFilter } from "../SongFilter";
import { SortOrder } from "../SongSort";
import { UserFilter } from "../UserFilter";
import cases from "./song-queries.json";
import userCases from "./user-filter-descriptions.json";

interface QueryCase {
  v3: string;
  v2?: string;
  normalized?: string;
  singleDance?: string;
  description: string;
}

interface V2Case {
  v2: string;
  v3: string | null;
  spelled?: string;
}

interface TreeCase {
  all?: TreeCase[];
  any?: TreeCase[];
  none?: TreeCase[];
  options?: string[];
  negated?: boolean;
  [kind: string]: unknown;
}

// Each side writes a v2 filter in its own way ("." or nothing for an empty cell), so compare what
// they read as
const v2 = (filter?: string) => (filter ? SongFilter.buildFilter(filter).query : undefined);

const readTree = (node: TreeCase): QueryNode => {
  const mode = (["all", "any", "none"] as GroupMode[]).find((m) => node[m]);
  if (mode) {
    return new QueryGroup(mode, ...(node[mode] ?? []).map(readTree));
  }
  const kind = Object.values(ConditionKinds).find((k) => node[k.name])!;
  return new QueryCondition(kind, node[kind.name] as string[], node.options, node.negated);
};

// The same numbers every run
const makeRandom = (seed: number) => {
  let state = seed;
  return (below: number): number => {
    state = (state * 48271) % 2147483647;
    return state % below;
  };
};
type Random = ReturnType<typeof makeRandom>;

const pick = <T>(random: Random, ...items: T[]): T => items[random(items.length)]!;
const times = <T>(count: number, make: () => T): T[] => Array.from({ length: count }, make);

const randomValues: Record<string, string[]> = {
  dance: ["SLS", "CHA", "SWZ", "LTN", "SLS+3", "CHA@110..120", "SLS+2@..100|-Odd,x:Other"],
  words: ["love", "rain (live)", "a,b;c\\", "moon -river", "`x", "."],
  tag: ["Pop:Music", "Rock:Music", "Holiday:Other", "Traditional:Style", "Odd;(x),\\y:Other"],
  tempo: ["110..120", "..100", "150..", "99.5..120.25"],
  length: ["..200", "150..250"],
  on: ["S", "I", "A"],
  user: [
    "me|l",
    "me|h",
    "jane|a",
    "me|d:SLS,CHA",
    "jane|x:LTN",
    "me|t:Holiday:Other",
    "me|r:Pop:Music:^",
    "jane|t:Flop:Other:CHA,ZZZ",
  ],
};

const randomRow = (random: Random): QueryCondition => {
  const kind = findConditionKind(pick(random, ...Object.keys(randomValues)))!;
  return new QueryCondition(
    kind,
    times(kind.takesAlternatives ? 1 + random(2) : 1, () =>
      pick(random, ...randomValues[kind.name]!),
    ),
    kind.options.filter(() => random(3) === 0),
    random(3) === 0,
  );
};

const randomGroup = (random: Random, depth: number, most: number): QueryGroup =>
  new QueryGroup(
    pick<GroupMode>(random, "all", "all", "any", "none"),
    ...times<QueryNode>(random(4), () =>
      depth < most && random(3) === 0 ? randomGroup(random, depth + 1, most) : randomRow(random),
    ),
  );

// Only the one error is a refusal
const readOrRefuse = (text: string): QueryGroup | undefined => {
  try {
    return parseQueryGroup(text);
  } catch (e) {
    if (e instanceof QueryFormatError) {
      return undefined;
    }
    throw new Error(`${text} gave ${e}`, { cause: e });
  }
};

/**
 * A made-up song: whether each value holds, or for a range, that it isn't known (undefined).
 * Written apart from the tree's own logic, to check that against.
 */
class Facts {
  private readonly facts = new Map<string, boolean | undefined>();

  constructor(private readonly random: Random) {}

  public holds(query: SongQuery): boolean {
    return (
      this.value(query.where) === true && !(query.hideBlocked && this.fact("user", "me|h", false))
    );
  }

  private fact(kind: string, value: string, range: boolean): boolean | undefined {
    const name = `${kind}:${value}`;
    if (!this.facts.has(name)) {
      this.facts.set(name, [true, false, undefined][this.random(range ? 3 : 2)]);
    }
    return this.facts.get(name);
  }

  private value(node: QueryNode): boolean | undefined {
    if (!(node instanceof QueryGroup)) {
      const name = [node.kind.name, ...node.options].join(".");
      const range = !node.kind.takesAlternatives;
      const any = Facts.any(node.values.map((v) => this.fact(name, v, range)));
      return node.negated ? Facts.not(any) : any;
    }
    // A group with nothing in it makes no difference
    const values = node.children.filter((n) => n.conditionCount > 0).map((n) => this.value(n));
    if (!values.length) {
      return true;
    }
    if (node.mode === "all") {
      return Facts.not(Facts.any(values.map(Facts.not)));
    }
    return node.mode === "any" ? Facts.any(values) : Facts.not(Facts.any(values));
  }

  private static not(value?: boolean): boolean | undefined {
    return value === undefined ? undefined : !value;
  }

  private static any(values: (boolean | undefined)[]): boolean | undefined {
    return values.includes(true) ? true : values.includes(undefined) ? undefined : false;
  }
}

describe("SongQuery", () => {
  beforeAll(() => {
    window.danceDatabase = loadDancesFromString(loadTestDances());
  });

  const queries: QueryCase[] = cases.queries;

  test("has the server's limits", () => {
    expect(maxQueryDepth).toEqual(cases.limits.depth);
    expect(maxQueryConditions).toEqual(cases.limits.conditions);
  });

  test.each(queries)("reads, writes and describes $v3", (c) => {
    const query = SongQuery.parse(c.v3);
    expect(query.toString()).toEqual(c.v3);
    expect(query.normalize().toString()).toEqual(c.normalized ?? c.v3);
    expect(query.description).toEqual(c.description);
    expect(query.singleDanceId).toEqual(c.singleDance);
  });

  test.each(queries)("spells $v3 in v2 when it can", (c) => {
    const query = SongQuery.parse(c.v3);
    expect(SongQueryConverter.toFilter(query)?.query).toEqual(v2(c.v2));
    const spelling = v2(c.v2) ?? query.normalize().toString();
    expect(SongQueryConverter.spelling(query)).toEqual(spelling);
    // And back to the same spelling
    const back = c.v2 ? SongQueryConverter.fromFilter(SongFilter.buildFilter(c.v2))! : query;
    expect(SongQueryConverter.spelling(back)).toEqual(spelling);
  });

  test.each(cases.trees)("builds the tree of $text", ({ text, tree }) => {
    const expected = readTree(tree as TreeCase);
    expect(expected.toString()).toEqual(text);
    expect(parseQueryGroup(text)).toEqual(expected);
  });

  test.each(cases.spellings)("reads $from in its one spelling", ({ from, to }) => {
    expect(readOrRefuse(from)?.toString() ?? null).toEqual(to);
  });

  test.each(cases.simplify)("simplifies $from", (c) => {
    const tree = parseQueryGroup(c.from);
    expect(tree.simplify().toString()).toEqual(c.simple);
    expect(tree.pushNegation().toString()).toEqual(c.pushed ?? c.simple);
  });

  const fromV2: V2Case[] = cases.fromV2;
  test.each(fromV2)("reads the v2 filter $v2", (c) => {
    const query = SongQueryConverter.fromFilter(SongFilter.buildFilter(c.v2));
    expect(query?.toString() ?? null).toEqual(c.v3);
    // And it keeps its spelling, unless the case says otherwise
    const spelled = query && SongQueryConverter.spelling(query);
    expect(spelled).toEqual(query && (c.spelled ?? v2(c.v2)));
  });

  test.each(cases.refused)("refuses %s", (text) => {
    expect(() => SongQuery.parse(text)).toThrow(QueryFormatError);
  });

  test("refuses a search that's too big", () => {
    const rows = (count: number) => `all(${times(count, () => "on:S").join(",")})`;
    expect(parseQueryGroup(rows(40)).conditionCount).toEqual(40);
    expect(() => parseQueryGroup(rows(41))).toThrow(QueryFormatError);
    expect(parseQueryGroup("all(any(all(any(on:S))))").depth).toEqual(4);
    // Too deep to follow, which mustn't be a stack overflow
    expect(() => parseQueryGroup("all(".repeat(100000))).toThrow(QueryFormatError);
  });

  // The clauses of user-filter-descriptions.json, so v2's user cell and v3's rows read the same
  const clauses = userCases.cases.flatMap((c) =>
    new UserFilter(c.cell).clauses.map((u) => u.query),
  );
  test.each(clauses.filter((c) => c !== "-me|h"))("reads the v2 clause %s as v2 does", (cell) => {
    const clause = new UserFilter(cell).first;
    const filter = SongFilter.buildFilter("v2-Advanced");
    filter.user = cell;
    const query = SongQueryConverter.fromFilter(filter)!;

    const row = query.where.children[0] as QueryCondition;
    expect(query.where.children).toHaveLength(1);
    expect(row.negated).toBe(!clause.include);
    // A vote for no dance that the site knows means "edited"
    const phrase = /voted for$/.test(clause.phrase)
      ? clause.phrase.replace("voted for", "edited")
      : clause.phrase;
    const positive = clause.include ? row : row.negate();
    expect(positive.phrase).toEqual((clause.isList ? "" : "that ") + phrase);

    // And it's the same clause on the way back
    const back = SongQueryConverter.toFilter(query)!;
    expect(SongQueryConverter.fromFilter(back)!.toString()).toEqual(query.toString());
  });

  test("reads hiding your blocked list as a setting, not a row", () => {
    expect(clauses).toContain("-me|h");
    const query = SongQueryConverter.fromFilter(SongFilter.buildFilter("v2-Advanced-----\\-me|h"))!;
    expect(query.hideBlocked).toBe(true);
    expect(query.where.children).toHaveLength(0);
  });

  test("random searches survive every trip", () => {
    const random = makeRandom(7);
    const inV2 = times(2000, () => {
      const where = randomGroup(random, 1, random(3) === 0 ? 1 : maxQueryDepth);
      const query = new SongQuery({
        where,
        sort: pick(
          random,
          undefined,
          undefined,
          new QuerySort(SortOrder.Title, undefined, true),
          new QuerySort(SortOrder.Dances, "SLS"),
        ),
        level: random(8),
        hideBlocked: random(2) === 0,
        page: 1 + random(3),
      });
      const text = query.toString();
      const read = SongQuery.parse(text);
      expect(read).toEqual(query);

      const simple = where.simplify();
      const pushed = where.pushNegation();
      expect(simple.simplify().toString()).toEqual(simple.toString());
      expect(simple.depth).toBeLessThanOrEqual(where.depth);
      expect(pushed.toString()).not.toContain("none(");

      const filter = SongQueryConverter.toFilter(query);
      const back = filter && SongQueryConverter.fromFilter(filter);
      times(8, () => {
        const facts = new Facts(random);
        const holds = facts.holds(query);
        expect({
          text,
          simple: facts.holds(new SongQuery({ ...query, where: simple })),
          pushed: facts.holds(new SongQuery({ ...query, where: pushed })),
          v2: facts.holds(back ?? query),
        }).toEqual({ text, simple: holds, pushed: holds, v2: holds });
      });
      return !!filter;
    }).filter((spelled) => spelled);

    // Or that wasn't tested
    expect(inV2.length).toBeGreaterThan(100);
  });

  test("random text is read or refused", () => {
    const random = makeRandom(11);
    const characters = "alnyoe(),;:\\!.|@+-0195 '^*SCH";
    times(5000, () => {
      const text = times(1 + random(3), () => 0).reduce(
        (t: string) => {
          const at = random(t.length);
          const added = random(2) === 0 ? "" : characters[random(characters.length)]! + t[at];
          return t.substring(0, at) + added + t.substring(at + 1);
        },
        randomGroup(random, 1, 3).toString(),
      );

      const tree = readOrRefuse(text) ?? new QueryGroup("all");
      const query = new SongQuery({ where: tree });
      expect(parseQueryGroup(tree.toString()).toString()).toEqual(tree.toString());
      expect(query.description).toMatch(/^(All songs|Songs )/);
      SongQueryConverter.toFilter(query);
    });
  });
});
