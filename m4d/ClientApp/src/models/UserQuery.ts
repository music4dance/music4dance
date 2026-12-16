import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { Tag } from "./Tag";

/**
 * One clause of a filter's user cell: `(+|-){user}|{modifier}[:{argument}]`. The user and
 * modifier are lowercased; the argument keeps its case, with `;` and `\` escaped by a backslash
 * (the cell separates clauses with `;`, see UserFilter). Modifiers: `l` favorites, `h` blocked,
 * `a` touched, `d`/`x` voted for/against (argument: dance ids, see danceArgument), `t` holds a
 * tag and `r` removed a tag (argument: one tag, see argumentTag).
 * See architecture/search/song-filter.md.
 */
export class UserQuery {
  namePseudo = "|p";
  queryPseudo = "[p]";

  private static readonly systemUserNames: Record<string, string> = {
    batch: "Anonymous Import",
    "batch-s": "Spotify",
    "batch-a": "Amazon Music",
    "batch-i": "iTunes",
    "batch-x": "Xbox Music",
    "batch-e": "EchoNest",
    "tempo-bot": "Tempo Bot",
    "artist-bot": "Artist Bot",
  };

  /** Service imports and algo bots — excludes Catalog ("batch") which is human-curated. */
  private static readonly algorithmicUserNames = new Set([
    "batch-s",
    "batch-a",
    "batch-i",
    "batch-x",
    "batch-e",
    "tempo-bot",
    "artist-bot",
  ]);

  /**
   * Escapes `\` and `;`. A trailing backslash is dropped: escaped, it would end the cell in `\`,
   * which the filter's own `\-` escape would join to the next cell.
   */
  public static escapeArgument(argument: string): string {
    return argument.replace(/\\+$/, "").replace(/\\/g, "\\\\").replace(/;/g, "\\;");
  }

  public static unescapeArgument(argument: string): string {
    return argument.replace(/\\(.)/g, "$1");
  }

  /** A vote clause's argument for these dance and group ids; undefined when there are none */
  public static danceArgument(ids: string[]): string | undefined {
    const kept = ids.map((id) => id.trim().toUpperCase()).filter((id) => !!id);
    return kept.length ? kept.join(",") : undefined;
  }

  public static fromParts(parts?: string, user?: string, argument?: string): UserQuery {
    if (!parts || parts === "NT") {
      return new UserQuery("");
    }

    if (parts.length !== 2) {
      throw new Error("parts should be exactly 2 characters");
    }

    let prefix = "";
    if (parts[0] === "I") {
      prefix = "+";
    } else if (parts[0] === "X") {
      prefix = "-";
    } else {
      throw new Error('1st character of parts must be "I" or "X"');
    }

    let suffix = "";
    switch (parts[1]) {
      case "D":
        suffix = "d";
        break;
      case "L":
        suffix = "l";
        break;
      case "H":
        suffix = "h";
        break;
      case "T":
        suffix = "a";
        break;
      case "X":
        suffix = "x";
        break;
      case "G":
        suffix = "t";
        break;
      case "R":
        suffix = "r";
        break;
      default:
        throw new Error(
          '2nd character of parts must be one of "L", "H", "T", "D", "X", "G" or "R"',
        );
    }

    const arg = argument ? `:${UserQuery.escapeArgument(argument)}` : "";
    return new UserQuery(`${prefix}${user ?? "me"}|${suffix}${arg}`);
  }

  private data: string;

  public constructor(query?: string) {
    this.data = this.normalize(query);
  }

  public get query(): string {
    return this.data;
  }

  public get isEmpty(): boolean {
    return !this.data;
  }

  public get include(): boolean {
    return this.data[0] === "+";
  }

  public get like(): boolean {
    return this.parts[1] === "L";
  }

  public get hate(): boolean {
    return this.parts[1] === "H";
  }

  public get tag(): boolean {
    return this.parts[1] === "T";
  }

  /** The modifier after the user, lowercased; empty when there is none */
  public get modifier(): string {
    const bar = this.data.indexOf("|");
    if (bar === -1) {
      return "";
    }
    const colon = this.data.indexOf(":", bar + 1);
    return this.data.substring(bar + 1, colon === -1 ? undefined : colon);
  }

  /** The argument after the modifier, unescaped; undefined when there is none */
  public get argument(): string | undefined {
    const bar = this.data.indexOf("|");
    const colon = bar === -1 ? -1 : this.data.indexOf(":", bar + 1);
    if (colon === -1 || colon === this.data.length - 1) {
      return undefined;
    }
    return UserQuery.unescapeArgument(this.data.substring(colon + 1));
  }

  /** The dance and group ids a vote clause names, uppercased; empty for no argument or no vote */
  public get argumentDanceIds(): string[] {
    const argument = this.argument;
    return argument && (this.modifier === "d" || this.modifier === "x")
      ? argument
          .split(",")
          .map((id) => id.trim().toUpperCase())
          .filter((id) => !!id)
      : [];
  }

  /** The tag a tag clause names; undefined for no argument or another kind of clause */
  public get argumentTag(): Tag | undefined {
    const argument = this.argument;
    return argument && this.isTagClause ? Tag.fromString(argument) : undefined;
  }

  /** Holds a tag (`t`) or removed it (`r`) */
  public get isTagClause(): boolean {
    return this.modifier === "t" || this.modifier === "r";
  }

  /** Favorites or blocked: a list clause rather than an activity clause */
  public get isList(): boolean {
    return this.like || this.hate;
  }

  public get userName(): string {
    const idx = this.data.indexOf("|");
    return this.data.substring(1, idx === -1 ? undefined : idx).replace(this.queryPseudo, "");
  }

  public get isAnonymous(): boolean {
    const userName = this.userName;
    return userName.indexOf("-") !== -1 && userName.length === 36;
  }

  public get isUnavailable(): boolean {
    return this.userName === "*unavailable*";
  }

  public get isPseudo(): boolean {
    return this.data.indexOf(this.queryPseudo) != -1;
  }

  public get isBatch(): boolean {
    const user = this.userName;
    return !!user && (user === "batch" || user.startsWith("batch-"));
  }

  /** True for algorithmic sources (streaming metadata, tempo-bot). False for Catalog and real users. */
  public get isAlgorithmic(): boolean {
    return UserQuery.algorithmicUserNames.has(this.userName);
  }

  public get displayName(): string {
    if (this.isUnavailable) {
      return "UNAVAILABLE";
    }
    if (this.isAnonymous) {
      return "Anonymous";
    }
    const systemName = UserQuery.systemUserNames[this.userName];
    if (systemName) {
      return systemName;
    }
    return this.userName;
  }

  public isDefault(userName?: string): boolean {
    if (!userName && !this.data) {
      return true;
    }
    const field = this.data?.toLowerCase();
    return field ? field === "-me|h" || field === `-${userName?.toLowerCase()}|h` : !field;
  }

  /** The clause alone, worded as UserFilter.description words it */
  public get description(): string {
    return this.isEmpty ? "" : `${this.include ? "including" : "excluding"} songs ${this.phrase}`;
  }

  /**
   * What the clause says about a song, to follow "songs": "in my favorites", "user1 voted for
   * Salsa". Users are named by displayName and dance ids the site doesn't know are left out.
   * Mirrors UserQuery.Phrase on the server; user-filter-descriptions.json holds the cases both
   * sides test.
   */
  public get phrase(): string {
    if (this.isEmpty) {
      return "";
    }

    const me = this.userName === "me";
    const user = me ? "I" : this.displayName;
    const my = me ? "my" : `${this.displayName}'s`;
    const tag = this.argumentTag?.value ?? "";
    switch (this.parts[1]) {
      case "L":
        return `in ${my} favorites`;
      case "H":
        return `in ${my} blocked list`;
      case "D":
        return `${user} voted for${this.argumentDanceNames}`;
      case "X":
        return `${user} voted against${this.argumentDanceNames}`;
      case "G":
        return `${user} tagged ${tag}`;
      case "R":
        return `${user} took the tag ${tag} off`;
      default:
        return `${user} edited`;
    }
  }

  private get argumentDanceNames(): string {
    const name = (id: string): string | undefined => {
      try {
        return safeDanceDatabase().fromId(id)?.name;
      } catch {
        // No dance data on the page: the id is all there is
        return id;
      }
    };
    const names = this.argumentDanceIds.map(name).filter((n): n is string => !!n);
    return names.length ? ` ${names.join(" or ")}` : "";
  }

  public get parts(): string {
    if (!this.data) {
      return "NT";
    }

    let ret = this.data[0] === "-" ? "X" : "I";

    if (this.data.indexOf("|") !== -1) {
      switch (this.modifier) {
        case "l":
          ret += "L";
          break;
        case "h":
          ret += "H";
          break;
        case "d":
          ret += "D";
          break;
        case "x":
          ret += "X";
          break;
        case "t":
          ret += "G";
          break;
        case "r":
          ret += "R";
          break;
        default:
          ret += "T";
      }
    } else {
      ret += "T";
    }

    return ret;
  }

  private normalize(query?: string): string {
    if (!query) {
      return "";
    }
    query = query.trim();
    if (!query) {
      return "";
    }
    if (query.toLowerCase() === "null") {
      return "null";
    }

    // The user and modifier are lowercased; an argument keeps its case
    const bar = query.indexOf("|");
    const colon = bar === -1 ? -1 : query.indexOf(":", bar + 1);
    query =
      colon === -1
        ? query.toLowerCase()
        : query.substring(0, colon).toLowerCase() + query.substring(colon);

    if (query.toLowerCase().endsWith(this.namePseudo)) {
      query = query.substring(0, query.length - this.namePseudo.length) + this.queryPseudo;
    }
    if (query[0] !== "+" && query[0] !== "-") {
      query = "+" + query;
    }
    if (query.indexOf("|") === -1) {
      query += "|";
    }
    return query;
  }
}
