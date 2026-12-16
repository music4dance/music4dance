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

const splitDances = (argument?: string): string[] =>
  (argument ?? "")
    .split(",")
    .map((id) => id.trim().toUpperCase())
    .filter((id) => !!id);

let nextKey = 0;

export function newRow(user: string, init?: Partial<Omit<ActivityRow, "key">>): ActivityRow {
  nextKey += 1;
  return { key: nextKey, include: true, user, action: "d", dances: [], ...init };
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
 * three kinds: `+l` keeps only favorites, `-l` drops them, and likewise `h` for blocked. A cell
 * that narrows to nothing (`+l;+h`) reads as the site default. With no list clauses at all, a
 * signed-in user (defaultUser) gets the site default, hiding their blocked list, and only when
 * the cell is otherwise empty too: a cell with activity clauses and no `-me|h` said "show my
 * blocked list" before this form split it up.
 */
export function listsFromFilter(filter: UserFilter, defaultUser?: string): UserLists {
  const lists = filter.clauses.filter((c) => c.isList);
  const user = lists[0]?.userName || defaultUser || "";
  const all = { favorites: true, unmarked: true, blocked: true };
  const siteDefault = { favorites: true, unmarked: true, blocked: false };
  if (lists.length === 0) {
    return { user, ...(filter.isEmpty && !!defaultUser ? siteDefault : all) };
  }
  const kept = lists
    .filter((c) => c.userName === user)
    .reduce((k, c) => {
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
  return { user, ...(listsKey(kept) ? kept : siteDefault) };
}

/**
 * The activity clauses of a cell as rows. A vote clause with no argument (the legacy form, which
 * takes the filter's dances) gets the filter's dances filled in.
 */
export function rowsFromFilter(filter: UserFilter, filterDances: string[]): ActivityRow[] {
  return filter.clauses
    .filter((c) => !c.isList && !c.isEmpty && c.query !== "null")
    .map((c) => {
      const action = actionFromModifier(c.modifier);
      const voted = action === "d" || action === "x";
      const tagged = action === "t" || action === "r";
      return newRow(c.userName, {
        include: c.include,
        action,
        dances: voted ? (c.argument ? splitDances(c.argument) : [...filterDances]) : [],
        tag: tagged ? c.argument : undefined,
      });
    });
}

/** The list clauses, or none when there's no user or the kinds kept can't be written */
function listClauses(lists: UserLists): UserQuery[] {
  const user = lists.user.trim();
  const parts = listParts[listsKey(lists)];
  return user && parts ? parts.map((p) => UserQuery.fromParts(p, user)) : [];
}

/** A row's clause, or undefined when the row isn't complete enough to mean anything */
export function rowClause(row: ActivityRow): UserQuery | undefined {
  const user = row.user.trim();
  if (!user) {
    return undefined;
  }
  const tagged = row.action === "t" || row.action === "r";
  if (tagged && !UserFilter.validTag(row.tag)) {
    return undefined;
  }
  const voted = row.action === "d" || row.action === "x";
  const argument = voted ? row.dances.join(",") : tagged ? row.tag : undefined;
  return UserQuery.fromParts(
    `${row.include ? "I" : "X"}${actionParts[row.action]}`,
    user,
    argument,
  );
}

/** The user cell the lists and rows write */
export function buildUserCell(lists: UserLists, rows: ActivityRow[]): string {
  const activities = rows.map(rowClause).filter((c): c is UserQuery => !!c);
  return UserFilter.fromClauses([...listClauses(lists), ...activities]).query;
}
