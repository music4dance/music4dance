import { Tag, TagCategory } from "@/models/Tag";
import { UserFilter } from "@/models/UserFilter";
import { UserQuery } from "@/models/UserQuery";

/**
 * The Advanced Search form's view of a filter's user cell: the list clauses (favorites and
 * blocked, for one user) and the activity rows. See architecture/search/song-filter.md.
 */

/** `d` voted for, `x` voted against, `t` tagged, `r` removed a tag, `a` edited */
export type ActivityAction = "d" | "x" | "t" | "r" | "a";

/**
 * Which of a user's three kinds of song to keep. Every song is in exactly one: in their
 * favorites, in their blocked list, or in neither (unmarked).
 */
export interface UserLists {
  user: string;
  favorites: boolean;
  unmarked: boolean;
  blocked: boolean;
}

export interface ActivityRow {
  /** Stable key for v-for; not part of the filter */
  key: number;
  include: boolean;
  user: string;
  action: ActivityAction;
  /** Dance and group ids, for `d` and `x` */
  dances: string[];
  /** One tag key, `Value:Category`, for `t` and `r` */
  tag?: string;
  /**
   * Dance and group ids the tag has to be on, for `t` and `r`; empty for anywhere on the song.
   * Apart from `dances`, so that changing a vote row into a tag row doesn't narrow it.
   */
  tagDances: string[];
}

export const activityActions: { value: ActivityAction; text: string }[] = [
  { value: "d", text: "voted for" },
  { value: "x", text: "voted against" },
  { value: "t", text: "tagged" },
  { value: "r", text: "removed tag" },
  { value: "a", text: "edited" },
];

const actionParts: Record<ActivityAction, string> = { d: "D", x: "X", t: "G", r: "R", a: "T" };

const actionFromModifier = (modifier: string): ActivityAction =>
  (["d", "x", "t", "r"].includes(modifier) ? modifier : "a") as ActivityAction;

let nextKey = 0;

export function newRow(user: string, init?: Partial<Omit<ActivityRow, "key">>): ActivityRow {
  nextKey += 1;
  return { key: nextKey, include: true, user, action: "d", dances: [], tagDances: [], ...init };
}

const listsKey = (lists: Pick<UserLists, "favorites" | "unmarked" | "blocked">): string =>
  `${lists.favorites ? "F" : ""}${lists.unmarked ? "U" : ""}${lists.blocked ? "B" : ""}`;

/**
 * The list clauses for each set of kinds kept, as `parts` for UserQuery.fromParts. Favorites and
 * blocked without unmarked, and nothing at all, have no entry: clauses are ANDed, so neither can
 * be written.
 */
const listParts: Record<string, string[]> = {
  FUB: [],
  FU: ["XH"],
  U: ["XL", "XH"],
  F: ["IL"],
  B: ["IH"],
  UB: ["XL"],
};

/** Whether the kinds kept can be written as list clauses */
export function listsExpressible(lists: UserLists): boolean {
  return listsKey(lists) in listParts;
}

/**
 * The list clauses of a cell, read for the first list clause's user. Each clause narrows the
 * three kinds: `+l` keeps only favorites, `-l` drops them, and likewise `h` for blocked. With no
 * list clauses at all, a signed-in user (defaultUser) gets the site default, hiding their blocked
 * list, and only when the cell is otherwise empty too: a cell with activity clauses and no
 * `-me|h` said "show my blocked list" before this form split it up. `fixed` holds the list
 * clauses the checkboxes can't show: another user's, and a set that keeps nothing (`+l;+h`),
 * which leaves the checkboxes on everything.
 */
function readLists(
  filter: UserFilter,
  defaultUser?: string,
): { lists: UserLists; fixed: UserQuery[] } {
  const lists = filter.clauses.filter((c) => c.isList);
  const user = lists[0]?.userName || defaultUser || "";
  const all = { favorites: true, unmarked: true, blocked: true };
  const siteDefault = { favorites: true, unmarked: true, blocked: false };
  if (lists.length === 0) {
    return { lists: { user, ...(filter.isEmpty && !!defaultUser ? siteDefault : all) }, fixed: [] };
  }
  const own = lists.filter((c) => c.userName === user);
  const others = lists.filter((c) => c.userName !== user);
  const kept = own.reduce((k, c) => {
    const only = c.like
      ? { favorites: true, unmarked: false, blocked: false }
      : { favorites: false, unmarked: false, blocked: true };
    return c.include
      ? {
          favorites: k.favorites && only.favorites,
          unmarked: false,
          blocked: k.blocked && only.blocked,
        }
      : {
          favorites: k.favorites && !only.favorites,
          unmarked: k.unmarked,
          blocked: k.blocked && !only.blocked,
        };
  }, all);
  return listsExpressible({ user, ...kept })
    ? { lists: { user, ...kept }, fixed: others }
    : { lists: { user, ...all }, fixed: [...own, ...others] };
}

/** The list clauses of a cell as the checkboxes show them (see readLists) */
export function listsFromFilter(filter: UserFilter, defaultUser?: string): UserLists {
  return readLists(filter, defaultUser).lists;
}

/**
 * The activity clauses of a cell as rows. A vote clause with no argument (the legacy form, which
 * takes the filter's dances) gets the filter's dances filled in; with no dances in the filter it
 * can't be a row, since a row needs a dance, and is left out.
 */
export function rowsFromFilter(filter: UserFilter, filterDances: string[]): ActivityRow[] {
  return filter.clauses
    .filter((c) => !c.isList && !c.isEmpty && c.query !== "null" && canBeRow(c, filterDances))
    .map((c) => {
      const action = actionFromModifier(c.modifier);
      const voted = action === "d" || action === "x";
      const tagClause = c.argumentTagClause;
      const argumentDances = c.argumentDanceIds;
      return newRow(c.userName, {
        include: c.include,
        action,
        dances: voted ? (argumentDances.length ? argumentDances : [...filterDances]) : [],
        tag: tagClause?.tag,
        tagDances: tagClause?.danceIds ?? [],
      });
    });
}

const legacyVoteAlone = (clause: UserQuery, filterDances: string[]): boolean =>
  (clause.modifier === "d" || clause.modifier === "x") &&
  clause.argumentDanceIds.length === 0 &&
  filterDances.length === 0;

/** A musical genre tag on a dance. Nothing can match it, and a row would leave it out. */
const genreOnDance = (clause: UserQuery): boolean =>
  !!clause.argumentTagClause?.danceIds.length && clause.argumentTag?.category === TagCategory.Music;

/** Whether a row can show the clause; a tag on the song only has no control */
const canBeRow = (clause: UserQuery, filterDances: string[]): boolean =>
  !legacyVoteAlone(clause, filterDances) &&
  !clause.argumentTagClause?.songOnly &&
  !genreOnDance(clause);

/** A user cell as the form holds it. See loadUserCell. */
export interface LoadedUserCell {
  lists: UserLists;
  rows: ActivityRow[];
  /** Clauses the form shows read-only, each with a remove button, and writes back unchanged */
  fixed: UserQuery[];
  /** Clauses past the limits or unusable, which the server ignores: dropped, with a note */
  dropped: UserQuery[];
}

/**
 * Splits a cell into what the form can edit and what it can only show. Read-only: list clauses
 * the checkboxes can't show (readLists), a legacy vote clause with no dances to fill in, a tag
 * clause for the song only or for a genre tag on a dance, and every activity clause for someone
 * who can't edit rows (signed out). Nothing loaded is changed unless the user changes it.
 */
export function loadUserCell(
  filter: UserFilter,
  options: { defaultUser?: string; filterDances: string[]; canEditRows: boolean },
): LoadedUserCell {
  const { lists, fixed } = readLists(filter, options.defaultUser);
  const activities = filter.clauses.filter((c) => !c.isList && c.query !== "null");
  const editable = options.canEditRows
    ? activities.filter((c) => canBeRow(c, options.filterDances))
    : [];
  return {
    lists,
    rows: options.canEditRows ? rowsFromFilter(filter, options.filterDances) : [],
    fixed: [...fixed, ...activities.filter((c) => !editable.includes(c))],
    dropped: filter.ignored,
  };
}

/** What's missing from a row before it can be searched, or undefined when nothing is */
export function rowProblem(row: ActivityRow): string | undefined {
  if (!row.user.trim()) {
    return "Enter a user name";
  }
  if ((row.action === "d" || row.action === "x") && row.dances.length === 0) {
    return "Choose at least one dance";
  }
  if (row.action === "t" || row.action === "r") {
    const tag = UserQuery.tagArgument(row.tag)?.tag;
    if (!tag) {
      return "Choose a tag";
    }
    if (row.tagDances.length && Tag.fromString(tag).category === TagCategory.Music) {
      return "Musical genre tags go on the song, not a dance";
    }
  }
  return undefined;
}

/** The list clauses, or none when there's no user or the kinds kept can't be written */
function listClauses(lists: UserLists): UserQuery[] {
  const user = lists.user.trim();
  const parts = listParts[listsKey(lists)];
  return user && parts ? parts.map((p) => UserQuery.fromParts(p, user)) : [];
}

/**
 * A row's clause, or undefined when the row isn't complete enough to mean anything (rowProblem).
 * A vote row needs a dance: with none, its clause would be the legacy form, which takes the
 * filter's dances, not "any dance" as the empty row looks.
 */
export function rowClause(row: ActivityRow): UserQuery | undefined {
  if (rowProblem(row)) {
    return undefined;
  }
  const voted = row.action === "d" || row.action === "x";
  const tagged = row.action === "t" || row.action === "r";
  const argument = voted
    ? UserQuery.danceArgument(row.dances)
    : tagged
      ? UserQuery.tagClauseArgument(row.tag!, row.tagDances)
      : undefined;
  return UserQuery.fromParts(
    `${row.include ? "I" : "X"}${actionParts[row.action]}`,
    row.user.trim(),
    argument,
  );
}

/** The user cell the lists, the read-only clauses and the rows write */
export function buildUserCell(
  lists: UserLists,
  rows: ActivityRow[],
  fixed: UserQuery[] = [],
): string {
  const activities = rows.map(rowClause).filter((c): c is UserQuery => !!c);
  return UserFilter.fromClauses([...listClauses(lists), ...fixed, ...activities]).query;
}
