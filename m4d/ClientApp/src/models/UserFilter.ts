import { UserQuery } from "./UserQuery";

/**
 * A filter's user cell: a list of UserQuery clauses separated by `;` (an argument escapes its own
 * `;`). A cell with one clause and no argument is exactly the single clause it has always been.
 * List clauses (favorites, blocked) come first, then activity clauses as entered, at most
 * MaxListClauses and MaxActivityClauses of them. Mirrors m4dModels/UserFilter.cs.
 * See architecture/search/song-filter.md.
 */
export class UserFilter {
  public static readonly MaxListClauses = 2;
  public static readonly MaxActivityClauses = 4;

  public readonly clauses: UserQuery[];
  public readonly ignored: UserQuery[];

  public constructor(cell?: string) {
    const all = UserFilter.split(cell ?? "")
      .map((c) => new UserQuery(c))
      .filter((q) => !q.isEmpty);

    if (all.length === 1 && all[0]!.query === "null") {
      this.clauses = all;
      this.ignored = [];
      return;
    }

    // A tag clause without a usable tag can't be planned: the server ignores it, and so does this
    const invalid = all.filter((q) => q.isTagClause && !UserFilter.validTag(q.argument));
    const clauses = all.filter((q) => q.query !== "null" && !invalid.includes(q));
    const lists = clauses.filter((q) => q.isList);
    const activities = clauses.filter((q) => !q.isList);
    this.clauses = [
      ...lists.slice(0, UserFilter.MaxListClauses),
      ...activities.slice(0, UserFilter.MaxActivityClauses),
    ];
    this.ignored = [
      ...lists.slice(UserFilter.MaxListClauses),
      ...activities.slice(UserFilter.MaxActivityClauses),
      ...invalid,
    ];
  }

  /**
   * A tag clause's argument when it is one tag, `Value` or `Value:Category`, trimmed; undefined
   * for anything else (mirrors UserFilter.ValidTag on the server).
   */
  public static validTag(argument?: string): string | undefined {
    const tag = argument?.trim();
    if (!tag || /^[+\-^]/.test(tag) || tag.includes("|") || tag.includes("\\")) {
      return undefined;
    }
    const parts = tag.split(":");
    return parts.length > 2 || parts.some((p) => !p.trim()) ? undefined : tag;
  }

  public static fromClauses(clauses: UserQuery[]): UserFilter {
    return new UserFilter(clauses.map((c) => c.query).join(";"));
  }

  public get isEmpty(): boolean {
    return this.clauses.every((c) => c.isEmpty || c.query === "null");
  }

  /** The first clause, or an empty one: for callers that only make sense for one user */
  public get first(): UserQuery {
    return this.clauses[0] ?? new UserQuery();
  }

  public get activityCount(): number {
    return this.clauses.filter((c) => !c.isList).length;
  }

  public get query(): string {
    return this.clauses.map((c) => c.query).join(";");
  }

  /** Nothing, or only the default "hide my blocked list" */
  public isDefault(userName?: string): boolean {
    return (
      this.clauses.length === 0 || (this.clauses.length === 1 && this.first.isDefault(userName))
    );
  }

  /** The clauses as one phrase, as describe() words them for a filter with more to say */
  public get description(): string {
    return this.describe();
  }

  /**
   * The clauses as one phrase: "excluding songs in my favorites, including songs user1 voted for
   * Salsa and that user2 tagged Holiday". A run of include clauses is joined with "and" (a song
   * has to match every one), a run of exclude clauses with "or" (matching any drops it). trivial
   * is for a filter with nothing else to say, which reads "All songs in my favorites" rather than
   * "All songs including songs in my favorites". Mirrors UserFilter.Description on the server;
   * user-filter-descriptions.json holds the cases both sides test.
   */
  public describe(trivial = false): string {
    return this.clauses
      .filter((c) => !c.isEmpty && c.query !== "null")
      .map((c, i, all) => {
        const lead = c.include ? "including songs " : "excluding songs ";
        if (i === 0) {
          return (trivial ? (c.include ? "" : "except those ") : lead) + c.phrase;
        }
        if (all[i - 1]!.include !== c.include) {
          return `, ${lead}${c.phrase}`;
        }
        return `${c.include ? " and " : " or "}${c.isList ? "" : "that "}${c.phrase}`;
      })
      .join("");
  }

  /**
   * Splits a cell on `;`, skipping any an argument escaped: each clause is a run of escaped
   * characters and anything but `;` or `\`. Empty clauses don't matter, since they're dropped.
   */
  private static split(cell: string): string[] {
    return cell.match(/(?:\\.|[^\\;])+/g) ?? [];
  }
}
