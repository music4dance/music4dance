import { DanceGroup } from "../DanceDatabase/DanceGroup";
import { SortOrder } from "../SongSort";
import { ConditionKinds } from "./ConditionKinds";
import { QueryCondition, QueryFormatError, QueryGroup, type QueryNode } from "./QueryNode";
import { parseQueryGroup } from "./QueryParser";
import { QuerySort } from "./QuerySort";

const header = /^v3-([a-z]+)-([a-z0-9@_]+|\.)-([1-9]|\.)-(h|\.)-([1-9][0-9]{0,5}|\.)-/i;

/** Every kind of bonus content (CruftFilter.AllCruft on the server) */
export const allBonusContent = 7;

export interface SongQueryParts {
  where: QueryGroup;
  action?: string;
  sort?: QuerySort;
  level?: number;
  hideBlocked?: boolean;
  page?: number;
}

/**
 * A whole search as a v3 filter has it: the tree (`where`) and what applies to all of it.
 *
 *     "v3-" action "-" sort "-" level "-" flags "-" page "-" where
 *
 * A part that isn't set is `.`, and `where` is last so that it can hold hyphens. SongQueryConverter
 * goes to and from v2, which stays the spelling of any search it can say. Nothing on the site uses
 * this yet, and SongFilter doesn't read v3. Mirrors m4dModels/Query/SongQuery.cs; see
 * architecture/plans/search-builder.md.
 */
export class SongQuery {
  public readonly where: QueryGroup;
  public readonly action: string;
  /** Undefined for the default: closest match when there are words to match, or else dance rating */
  public readonly sort?: QuerySort;
  /** The bonus content to add, as the server's CruftFilter bits */
  public readonly level: number;
  /** Leave out the songs that the user has blocked */
  public readonly hideBlocked: boolean;
  public readonly page: number;

  public constructor(parts: SongQueryParts) {
    this.where = parts.where;
    this.action = parts.action ?? "Advanced";
    this.sort = parts.sort;
    this.level = parts.level ?? 0;
    this.hideBlocked = parts.hideBlocked ?? false;
    this.page = parts.page ?? 1;
  }

  /** Reads a v3 filter; anything else throws QueryFormatError */
  public static parse(text: string): SongQuery {
    const match = header.exec(text);
    if (!match) {
      throw new QueryFormatError("Not a v3 search");
    }

    const part = (index: number): string | undefined =>
      match[index] === "." ? undefined : match[index];
    const sort = part(2);
    const query = new SongQuery({
      where: parseQueryGroup(text.substring(match[0].length)),
      action: canonicalAction(match[1] ?? ""),
      sort: sort ? QuerySort.parse(sort) : undefined,
      level: Number(part(3) ?? 0),
      hideBlocked: !!part(4),
      page: Number(part(5) ?? 1),
    });
    if (sort && !query.sort) {
      throw new QueryFormatError("Unknown sort");
    }
    if (query.level > allBonusContent) {
      throw new QueryFormatError("Unknown level");
    }
    return query;
  }

  /** The same search with its tree simplified, and no dance in the sort that the tree already gives it */
  public normalize(): SongQuery {
    const where = this.where.simplify();
    const implied = this.sort?.danceId && this.sort.danceId === singleDance(where);
    return new SongQuery({ ...this, where, sort: implied ? this.sort?.withoutDance : this.sort });
  }

  /**
   * The dance that every result is sure to be: the outer "all" has one row that says what a song is
   * danced as, and it names one dance. A like on a page of one dance's songs is also a vote for that
   * dance, so a wrong answer would record votes that nobody cast.
   */
  public get singleDanceId(): string | undefined {
    return singleDance(this.where);
  }

  /** The sort with the default filled in. Without words, there's nothing to be closest to */
  public get effectiveSort(): QuerySort {
    return this.sort && this.sort.id !== SortOrder.Match
      ? this.sort
      : new QuerySort(hasWords(this.where.pushNegation()) ? SortOrder.Match : SortOrder.Dances);
  }

  public get description(): string {
    const sort = this.effectiveSort;
    return (
      describe(this.where.simplify()) +
      (this.hideBlocked ? ", hiding the ones I've blocked" : "") +
      (sort.id === SortOrder.Comments ? ", including only songs with comments" : "") +
      `. ${sort.description}`
    );
  }

  /** The v3 filter. SongQueryConverter.spelling gives the one to use in a link */
  public toString(): string {
    return [
      "v3",
      this.action,
      this.sort ?? ".",
      this.level || ".",
      this.hideBlocked ? "h" : ".",
      this.page > 1 ? this.page : ".",
      this.where,
    ].join("-");
  }
}

/** One spelling for the two that mean the same page; raw searches have no tree */
export function canonicalAction(action: string): string {
  const lower = action.toLowerCase();
  if (lower === "customsearch" || !/^[a-z]+$/.test(lower)) {
    throw new QueryFormatError("Not an action for a v3 search");
  }
  return ["Advanced", "Index"].find((a) => a.toLowerCase() === lower) ?? action;
}

function singleDance(where: QueryGroup): string | undefined {
  const all = where.pushNegation();
  const rows = all.mode === "all" ? all.children : [];
  const danced = rows
    .filter((r) => r instanceof QueryCondition)
    .filter((r) => r.kind === ConditionKinds.Dance && !r.negated);
  const dances = danced.length === 1 ? ConditionKinds.Dance.dances(danced[0]!) : [];
  const dance = dances.length === 1 ? dances[0]?.dance : undefined;
  return dance && !DanceGroup.isGroup(dance) ? dance.id : undefined;
}

function hasWords(node: QueryNode): boolean {
  return node instanceof QueryGroup
    ? node.children.some(hasWords)
    : node.kind === ConditionKinds.Words && !node.negated;
}

function describe(where: QueryGroup): string {
  if (!where.children.length) {
    return "All songs";
  }
  return `Songs ${where.mode === "all" ? where.children.map(lead).join(", ") : lead(where)}`;
}

const lead = (node: QueryNode): string =>
  node instanceof QueryGroup ? `matching ${inner(node)}` : inner(node);

const inner = (node: QueryNode): string =>
  node instanceof QueryGroup
    ? `${node.mode} of (${node.children.map(inner).join("; ")})`
    : node.phrase;
