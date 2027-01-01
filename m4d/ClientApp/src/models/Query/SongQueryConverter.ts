import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { DanceGroup } from "../DanceDatabase/DanceGroup";
import { DanceQuery } from "../DanceQuery";
import { DanceQueryItem } from "../DanceQueryItem";
import { KeywordQuery } from "../KeywordQuery";
import { SongFilter } from "../SongFilter";
import { SortOrder } from "../SongSort";
import { TagCategory } from "../Tag";
import type { TagQuery } from "../TagQuery";
import { UserFilter } from "../UserFilter";
import { UserQuery } from "../UserQuery";
import { ConditionKinds } from "./ConditionKinds";
import { DanceValue } from "./DanceKind";
import { QueryCondition, QueryFormatError, QueryGroup, type QueryNode } from "./QueryNode";
import { QueryRange } from "./QueryRange";
import { QuerySort } from "./QuerySort";
import { allBonusContent, canonicalAction, SongQuery } from "./SongQuery";
import { canonicalTag, isInCategory, songOnly } from "./TagKind";
import { userClause } from "./UserKind";
import { allWords } from "./WordsKind";

const fields = [
  { option: "title", field: "Title" },
  { option: "artist", field: "Artist" },
  { option: "album", field: "Albums" },
];

const hidden = "me|h";

/**
 * Between a v2 filter and a SongQuery. v2 stays the spelling of every search it can say, so that a
 * search has one spelling and existing links never change; `spelling` is where that's decided.
 * Mirrors m4dModels/Query/SongQueryConverter.cs, and song-queries.json holds the cases both sides
 * test.
 */
export class SongQueryConverter {
  /** The filter string to use for a search: v2 when it can say it, or else v3 */
  public static spelling(query: SongQuery): string {
    return SongQueryConverter.toFilter(query)?.query ?? query.normalize().toString();
  }

  /**
   * A v1 or v2 filter as a query; undefined for one that rows can't show (a raw search, a dance or
   * a tag that v3 would refuse, more rows than it takes). It's the same search, with one exception:
   * a tempo range and a `*` on one of several dances becomes that dance's own tempo, which no longer
   * limits the others. So keep the filter until the user changes something.
   */
  public static fromFilter(filter: SongFilter): SongQuery | undefined {
    if (filter.isRaw || !(filter.danceQuery as DanceQuery).isValid) {
      return undefined;
    }
    try {
      return read(filter);
    } catch (e) {
      if (e instanceof QueryFormatError) {
        return undefined;
      }
      throw e;
    }
  }

  /** The v2 filter for a query, or undefined when only v3 can say it */
  public static toFilter(query: SongQuery): SongFilter | undefined {
    const normal = query.normalize();
    const rows = toRows(normal.where);
    const filter = rows && write(normal, rows);
    if (!filter) {
      return undefined;
    }

    // v2 has corners that a value can fall into (a search for ".", a dance tag with a comma in it),
    // so it has to read back as the same search
    const back = SongQueryConverter.fromFilter(SongFilter.buildFilter(filter.query));
    return back && key(back, toRows(back.where)) === key(normal, rows) ? filter : undefined;
  }
}

// ---- From v2 ----

function read(filter: SongFilter): SongQuery | undefined {
  const tempo = toRange(filter.tempoMin, filter.tempoMax);
  const length = toRange(filter.lengthMin, filter.lengthMax);

  // v2's one tempo range is the tempo of its one dance, or of the one it marks
  const danceQuery = filter.danceQuery;
  const dances = danceQuery.danceQueryItems;
  const marked = filter.singleDance ? undefined : danceQuery.primaryDanceId;
  const tempoDance = tempo && (filter.singleDance ? dances[0]?.id : marked);
  if (tempoDance && !dances.some((d) => d.id === tempoDance)) {
    // Marked within a group, whose tempo can't be one member's
    return undefined;
  }

  const values = dances.map((d) =>
    new DanceValue(
      d.id,
      d.threshold,
      d.id === tempoDance ? tempo : undefined,
      qualifiedTags(d.tagQuery),
    ).toString(),
  );
  const danceRows = danceQuery.isExclusive ? values.map((v) => [v]) : values.length ? [values] : [];

  const services = SongFilter.splitPurchase(filter.purchase);
  const clauses = filter.userFilter.clauses.filter((c) => !c.isEmpty && c.query !== "null");
  const isHide = (c: UserQuery) => !c.include && c.userName === "me" && c.hate;

  const where = new QueryGroup(
    "all",
    ...danceRows.map((v) => new QueryCondition(ConditionKinds.Dance, v)),
    ...readWords(filter.keywordQuery),
    ...readTags(filter.tagQuery),
    ...(tempo && !tempoDance ? [new QueryCondition(ConditionKinds.Tempo, [tempo.toString()])] : []),
    ...(length ? [new QueryCondition(ConditionKinds.Length, [length.toString()])] : []),
    ...readServices(services.include, false),
    ...readServices(services.exclude, true),
    ...clauses.filter((c) => !isHide(c)).flatMap((c) => readUser(c, dances)),
  );

  return where.isWithinLimits
    ? new SongQuery({
        where,
        action: readAction(filter),
        sort: readSort(filter, marked),
        level: (filter.level || 0) & allBonusContent,
        hideBlocked: clauses.some(isHide),
        page: Math.max(filter.page || 1, 1),
      })
    : undefined;
}

function toRange(min?: number, max?: number): QueryRange | undefined {
  const ends = [min, max].map((n) => (Number.isNaN(n) ? undefined : n));
  const range = new QueryRange(...ends);
  if (range.isEmpty) {
    return undefined;
  }
  return (range.min ?? 0) > (range.max ?? Infinity) ? new QueryRange(range.max, range.min) : range;
}

// The server reads the old simple and advanced actions this way
function readAction(filter: SongFilter): string {
  const action = filter.action ?? "Index";
  return canonicalAction(
    filter.isAzure ? (/advanced/i.test(action) ? "Advanced" : "Index") : action,
  );
}

// A sort that v2 doesn't know is the default, as it is for v2, and so is the closest match
function readSort(filter: SongFilter, marked?: string): QuerySort | undefined {
  const order = (filter.sortOrder ?? "").replace(/_asc/gi, "");
  const sort = order.includes("@") ? undefined : QuerySort.parse(order);
  const byDefault = filter.TextSearch ? SortOrder.Match : SortOrder.Dances;
  const id = sort && sort.id !== SortOrder.Match ? sort.id : byDefault;
  return marked && QuerySort.takesDance(id) ? new QuerySort(id, marked, sort?.descending) : sort;
}

function readWords(keywords: KeywordQuery): QueryCondition[] {
  return keywords.clauses.map((c) => {
    const field = fields.filter((f) => f.field === c.field).map((f) => f.option);
    const options = keywords.isLucene ? [allWords, ...field] : [];
    return new QueryCondition(ConditionKinds.Words, [c.value], options);
  });
}

function readTags(query: TagQuery): QueryCondition[] {
  // Only a dance has styles, so v2 looks for those on the dances even with a ^
  const options = (tag: string) =>
    query.excludeDanceTags && !isInCategory(tag, TagCategory.Style) ? [songOnly] : [];
  const signed = (sign: string) =>
    qualifiedTags(query)
      .filter((t) => t.startsWith(sign))
      .map((t) => {
        const tag = canonicalTag(t.substring(1));
        if (!tag) {
          throw new QueryFormatError("Unknown tag");
        }
        return tag;
      });
  const excluded = [true, false].map((limited) =>
    signed("-").filter((t) => options(t).length > 0 === limited),
  );

  // Every tag is wanted, and none of the excluded ones are
  return [
    ...signed("+").map((t) => new QueryCondition(ConditionKinds.Tag, [t], options(t))),
    ...excluded
      .filter((tags) => tags.length)
      .map((tags) => new QueryCondition(ConditionKinds.Tag, tags, options(tags[0]!), true)),
  ];
}

// As the server reads a list: with a sign on any of the tags, the ones without are ignored
function qualifiedTags(query?: TagQuery): string[] {
  const tags = (query?.tagList.summary ?? "")
    .split("|")
    .map((t) => t.trim())
    .filter((t) => t);
  const signed = tags.filter((t) => /^[+-]/.test(t));
  return signed.length ? signed : tags.map((t) => `+${t}`);
}

const readServices = (services: string | undefined, negated: boolean): QueryCondition[] =>
  services ? [new QueryCondition(ConditionKinds.Service, [...services], [], negated)] : [];

function readUser(clause: UserQuery, dances: DanceQueryItem[]): QueryCondition[] {
  const row = (modifier: string, argument?: string, negated = !clause.include) =>
    new QueryCondition(
      ConditionKinds.User,
      [`${clause.userName}|${modifier}${argument ? `:${argument}` : ""}`],
      [],
      negated,
    );

  switch (clause.modifier) {
    case "d":
    case "x": {
      // A vote without dances is for the filter's own, and without those it's any edit
      const own = clause.argumentDanceIds.filter((id) => safeDanceDatabase().fromId(id));
      const voted = UserQuery.danceArgument(own.length ? own : dances.map((d) => d.id));
      return [voted ? row(clause.modifier, voted) : row("a")];
    }
    case "t":
    case "r":
      return [row(clause.modifier, clause.argument)];
    case "l":
    case "h":
    case "a":
      return [row(clause.modifier)];
    default:
      // Including a user with no modifier leaves out what they blocked
      return clause.include ? [row("a"), row("h", undefined, true)] : [row("a")];
  }
}

// ---- To v2 ----

/**
 * The search as rows that all have to match, or undefined when it takes groups. "Any of (Salsa;
 * Cha Cha)" is one row with two dances, and "not Pop, not Rock" is one that says not either.
 */
function toRows(where: QueryGroup): QueryCondition[] | undefined {
  const pushed = where.pushNegation();
  const tree = pushed.mode === "any" ? new QueryGroup("all", pushed) : pushed;
  const rows = tree.children.map((c) => (c instanceof QueryGroup ? merge(c.children, false) : [c]));
  // Left with more than one, a group is a real "or"
  const conditions = rows
    .flatMap((r) => (r.length === 1 ? r : []))
    .filter((r) => r instanceof QueryCondition);
  return conditions.length === rows.length
    ? distinct(merge(conditions, true).flatMap(split))
    : undefined;
}

// Conditions that differ only in their values, as one
function merge<T extends QueryNode>(nodes: readonly T[], negated: boolean): (T | QueryCondition)[] {
  const groups = new Map<string, T[]>();
  nodes.forEach((n) => {
    const merges = n instanceof QueryCondition && n.negated === negated && n.kind.takesAlternatives;
    const name = merges ? [n.kind.name, ...n.options].join(".") : `(${n})`;
    groups.set(name, [...(groups.get(name) ?? []), n]);
  });
  return [...groups.values()].map((group) => {
    const first = group[0]!;
    if (!(first instanceof QueryCondition) || !first.kind.takesAlternatives) {
      return first;
    }
    const values = group.flatMap((n) => (n instanceof QueryCondition ? n.values : []));
    return new QueryCondition(first.kind, values, first.options, first.negated);
  });
}

// v2 has a clause for each thing a user did
const split = (row: QueryCondition): QueryCondition[] =>
  row.negated && row.kind === ConditionKinds.User
    ? row.values.map((v) => new QueryCondition(row.kind, [v], [], true))
    : [row];

const distinct = (rows: QueryCondition[]): QueryCondition[] => [
  ...new Map(rows.map((r) => [r.toString(), r])).values(),
];

function write(query: SongQuery, rows: QueryCondition[]): SongFilter | undefined {
  const of = (kind: QueryCondition["kind"], negated = false) =>
    rows.filter((r) => r.kind === kind && r.negated === negated);
  const { Dance, Words, Tag, Tempo, Length, Service, User } = ConditionKinds;

  // v2 can only leave out tags, services and what a user did, and has one range of each kind
  const canLeaveOut: QueryCondition["kind"][] = [Tag, Service, User];
  if (
    rows.some((r) => r.negated && !canLeaveOut.includes(r.kind)) ||
    [Tempo, Length, Service].some((k) => of(k).length > 1)
  ) {
    return undefined;
  }

  const filter = new SongFilter();
  filter.version = 2;
  filter.action = query.action;
  filter.sortOrder = writeSort(query);
  filter.level = query.level || undefined;
  filter.page = query.page > 1 ? query.page : undefined;
  filter.purchase = SongFilter.joinPurchase(
    of(Service).flatMap((r) => r.values),
    of(Service, true).flatMap((r) => r.values),
  );

  const length = of(Length).map((r) => Length.range(r))[0];
  filter.lengthMin = length?.min;
  filter.lengthMax = length?.max;

  const tempo = of(Tempo).map((r) => Tempo.range(r))[0];
  return writeDances(filter, query, of(Dance), tempo) &&
    writeWords(filter, of(Words)) &&
    writeTags(filter, [...of(Tag), ...of(Tag, true)]) &&
    writeUsers(
      filter,
      query,
      rows.filter((r) => r.kind === User),
    )
    ? filter
    : undefined;
}

// A mark makes the default sort that dance's, and the search form leaves out the default
function writeSort(query: SongQuery): string | undefined {
  const { sort } = query;
  const byDefault =
    sort?.id === SortOrder.Dances &&
    sort.danceId &&
    !sort.descending &&
    new SongQuery({ ...query, sort: undefined }).effectiveSort.id === SortOrder.Dances;
  return byDefault ? undefined : sort?.withoutDance.toString();
}

function writeDances(
  filter: SongFilter,
  query: SongQuery,
  rows: QueryCondition[],
  songTempo?: QueryRange,
): boolean {
  const exclusive = rows.length > 1;
  if (exclusive && rows.some((r) => r.values.length > 1)) {
    return false;
  }

  const dances = rows.flatMap((r) => ConditionKinds.Dance.dances(r));
  const isGroup = (d: DanceValue) => !!d.dance && DanceGroup.isGroup(d.dance);
  const single = dances.length === 1 && !isGroup(dances[0]!);
  const [timed, ...others] = dances.filter((d) => d.tempo);
  const marked = query.sort?.danceId;
  if (timed) {
    // v2's range has to be for every result, and it's the marked dance's if there's more than one.
    // A mark also changes what a dance or tempo sort goes by
    if (
      others.length ||
      songTempo ||
      isGroup(timed) ||
      !(single || exclusive) ||
      (exclusive && (marked ?? timed.danceId) !== timed.danceId) ||
      (exclusive && !marked && QuerySort.takesDance(query.effectiveSort.id))
    ) {
      return false;
    }
  } else if (songTempo && (single || marked)) {
    return false;
  }

  const tempo = timed?.tempo ?? songTempo;
  filter.tempoMin = tempo?.min;
  filter.tempoMax = tempo?.max;

  const mark = timed && !single ? timed.danceId : marked;
  const marks = mark ? findMarked(dances, mark) : undefined;
  if (mark && !marks) {
    return false;
  }

  const danceQuery = DanceQuery.fromParts(
    dances.map((d) =>
      new DanceQueryItem({
        id: d.danceId,
        threshold: d.threshold,
        tags: d.tags.join("|"),
        primary: d === marks,
        primaryTargetId: d === marks && d.danceId !== mark ? mark : undefined,
      }).toString(),
    ),
    exclusive,
  );
  filter.dances = danceQuery.query || undefined;
  // It isn't when a tag has a comma in it
  return danceQuery.isValid;
}

/** The dance itself, or else a group it's in */
function findMarked(dances: DanceValue[], id: string): DanceValue | undefined {
  return (
    dances.find((d) => d.danceId === id) ??
    dances.find(
      (d) => d.dance && DanceGroup.isGroup(d.dance) && d.dance.dances.some((m) => m.id === id),
    )
  );
}

function writeWords(filter: SongFilter, rows: QueryCondition[]): boolean {
  if (rows.some((r) => r.values.length > 1)) {
    return false;
  }
  if (rows.length === 1 && !rows[0]!.options.length) {
    filter.searchString = rows[0]!.values[0];
    return true;
  }

  // Otherwise it's all of the words, in one field or in any
  const named = rows.map((r) => fields.filter((f) => r.options.includes(f.option)));
  const parts = rows.map((r, i) => ({
    field: named[i]?.[0]?.field ?? KeywordQuery.Everywhere,
    value: r.values[0] ?? "",
  }));
  if (
    rows.some((r) => !r.options.includes(allWords)) ||
    named.some((n) => n.length > 1) ||
    named.filter((n) => !n.length).length > 1
  ) {
    return false;
  }

  filter.searchString = parts.length ? KeywordQuery.allWords(parts).query : undefined;
  return true;
}

function writeTags(filter: SongFilter, rows: QueryCondition[]): boolean {
  const tags = rows.flatMap((r) =>
    r.values.map((v) => ({ text: (r.negated ? "-" : "+") + v, songOnly: !!r.options.length })),
  );
  const limited = tags.some((t) => t.songOnly);
  // One ^ is for every tag but the styles, which it makes no difference to
  if (
    rows.some((r) => !r.negated && r.values.length > 1) ||
    tags.some((t) => t.songOnly !== limited && !isInCategory(t.text, TagCategory.Style))
  ) {
    return false;
  }

  filter.tags = tags.length ? (limited ? "^" : "") + tags.map((t) => t.text).join("|") : undefined;
  return true;
}

function writeUsers(filter: SongFilter, query: SongQuery, rows: QueryCondition[]): boolean {
  if (rows.some((r) => r.values.length > 1)) {
    return false;
  }

  const clauses = [
    ...(query.hideBlocked ? [userClause(hidden, false)] : []),
    ...rows.map((r) => userClause(r.values[0]!, !r.negated)),
  ];
  const users = UserFilter.fromClauses([...new Map(clauses.map((c) => [c.query, c])).values()]);
  filter.user = users.query || undefined;
  // It drops what's over its limits, which would change the search
  return !users.ignored.length;
}

/** What a search says, whatever order its rows and values are in */
function key(query: SongQuery, rows: QueryCondition[] = []): string {
  const isHide = (r: QueryCondition) =>
    r.kind === ConditionKinds.User && r.negated && r.values.join() === hidden;
  return [
    query.sort,
    query.level,
    query.hideBlocked || rows.some(isHide),
    query.page,
    ...rows
      .filter((r) => !isHide(r))
      .map((r) => new QueryCondition(r.kind, [...r.values].sort(), r.options, r.negated).toString())
      .sort(),
  ].join("\n");
}
