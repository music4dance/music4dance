import { jsonMember, jsonObject } from "typedjson";
import { DanceQuery } from "./DanceQuery";
import { DanceQueryBase } from "./DanceQueryBase";
import { PurchaseInfo } from "./Purchase";
import { RawDanceQuery } from "./RawDanceQuery";
import { SongSort, SortOrder } from "./SongSort";
import { UserFilter } from "./UserFilter";
import type { UserQuery } from "./UserQuery";
import { KeywordQuery } from "./KeywordQuery";
import { TagQuery } from "./TagQuery";

const subChar = "\u001a";
const defaultAction = "Index";

@jsonObject
export class SongFilter {
  public static buildFilter(input: string): SongFilter {
    const filter = new SongFilter();

    // Clean up subChar artifacts from URL decoding before parsing
    // When URLs are encoded/decoded, the subChar (\u001a) used for escaping hyphens
    // can end up in the filter string and needs to be removed
    const cleanInput = input.replaceAll(subChar, "");

    const cells = SongFilter.splitFilter(cleanInput);

    let idx = 0;

    const versionString = SongFilter.readCell(cells, 0);

    filter.version = versionString?.toLocaleLowerCase() === "v2" ? 2 : 1;
    if (filter.version > 1) {
      idx += 1;
    }
    filter.action = SongFilter.readCell(cells, idx++) ?? defaultAction;
    filter.dances = SongFilter.readCell(cells, idx++);
    filter.sortOrder = SongFilter.readCell(cells, idx++);
    filter.searchString = SongFilter.readCell(cells, idx++);
    filter.purchase = SongFilter.readCell(cells, idx++);
    filter.user = SongFilter.readCell(cells, idx++);
    [filter.tempoMin, filter.tempoMax] = SongFilter.orderRange(
      SongFilter.readTempoCell(cells, idx++),
      SongFilter.readTempoCell(cells, idx++),
    );
    if (filter.version > 1) {
      [filter.lengthMin, filter.lengthMax] = SongFilter.orderRange(
        SongFilter.readNumberCell(cells, idx++),
        SongFilter.readNumberCell(cells, idx++),
      );
    }
    filter.page = SongFilter.readNumberCell(cells, idx++);
    filter.tags = SongFilter.readCell(cells, idx++);
    filter.level = SongFilter.readNumberCell(cells, idx++);

    return filter;
  }

  // Purchase packs two independent service selections into one field: services the song
  // must be available on, and services it must NOT be available on. 'N' (unused by any
  // service code) separates them — "IS" means available on ITunes or Spotify, "NIS" means
  // available on neither, "SNR" means available on Spotify but not ISRC.
  public static splitPurchase(purchase?: string): { include?: string; exclude?: string } {
    if (!purchase) {
      return {};
    }

    const idx = purchase.indexOf("N");
    if (idx === -1) {
      return { include: purchase };
    }

    return {
      include: purchase.slice(0, idx) || undefined,
      exclude: purchase.slice(idx + 1) || undefined,
    };
  }

  public static joinPurchase(include: string[], exclude: string[]): string | undefined {
    const purchase = include.join("") + (exclude.length ? `N${exclude.join("")}` : "");
    return purchase || undefined;
  }

  private static splitFilter(input: string): string[] {
    return input
      .replaceAll("\\-", subChar)
      .split("-")
      .map((s) => s.trim().replaceAll(subChar, "-"));
  }

  private static readCell(cells: string[], index: number): string | undefined {
    return cells.length >= index && cells[index] && cells[index] !== "." ? cells[index] : undefined;
  }

  // Like the server, a cell that isn't a number is as good as empty, and only a tempo has a fraction
  private static readNumberCell(
    cells: string[],
    index: number,
    pattern = /^-?\d+$/,
  ): number | undefined {
    const val = SongFilter.readCell(cells, index);
    return val && pattern.test(val) ? Number(val) : undefined;
  }

  private static readTempoCell(cells: string[], index: number): number | undefined {
    return SongFilter.readNumberCell(cells, index, /^-?\d+(\.\d+)?$/);
  }

  // Like the server, 0 is no limit, and a range the wrong way round is turned the right way
  private static orderRange(min?: number, max?: number): [number | undefined, number | undefined] {
    return min && max && min > max ? [max, min] : [min || undefined, max || undefined];
  }

  @jsonMember(Number) public version?: number = 1;
  @jsonMember(String) public action?: string = "index";
  @jsonMember(String) public searchString?: string;
  @jsonMember(String) public dances?: string;
  @jsonMember(String) public sortOrder?: string;
  @jsonMember(String) public purchase?: string;
  @jsonMember(String) public user?: string;
  @jsonMember(Number) public tempoMin?: number;
  @jsonMember(Number) public tempoMax?: number;
  @jsonMember(Number) public lengthMin?: number;
  @jsonMember(Number) public lengthMax?: number;
  @jsonMember(Number) public page?: number;
  @jsonMember(String) public tags?: string;
  @jsonMember(Number) public level?: number;

  public clone(): SongFilter {
    return SongFilter.buildFilter(this.query);
  }

  public get encodedQuery(): string {
    return encodeURIComponent(this.query);
  }

  public get query(): string {
    return this.isRaw ? this.rawFilterQuery : this.normalFilterQuery;
  }

  public get TextSearch(): boolean {
    return !!this.searchString;
  }

  private get normalFilterQuery(): string {
    const tempoMin = this.tempoMin ? this.tempoMin.toString() : "";
    const tempoMax = this.tempoMax ? this.tempoMax.toString() : "";
    const lengthMin = this.lengthMin ? this.lengthMin.toString() : "";
    const lengthMax = this.lengthMax ? this.lengthMax.toString() : "";
    const level = this.level ? this.level : "";

    const ret =
      `v2-${this.action ?? defaultAction}-${this.encode(this.danceQuery.query)}-${this.encode(this.sortOrder)}-` +
      `${this.encode(this.searchString)}-${this.encode(this.purchase)}-${this.encode(this.user)}-` +
      `${tempoMin}-${tempoMax}-${lengthMin}-${lengthMax}-${this.cleanPage}-${this.encode(
        this.tags,
      )}-${level}`;

    return this.trimEnd(ret, ".-");
  }

  private get rawFilterQuery(): string {
    const ret =
      `${this.action}-${this.encode(this.dances ?? "")}-${this.encode(this.sortOrder ?? "")}-` +
      `${this.encode(this.searchString)}-${this.encode(this.purchase ?? "")}-${this.encode(
        this.user ?? "",
      )}-` +
      `--${this.cleanPage}-${this.encode(this.tags)}-${this.level?.toString() ?? ""}`;

    return this.trimEnd(ret, ".-");
  }

  public getPlayListRef(user?: string): string | undefined {
    return this.getRef("createspotify", user);
  }

  public getExportRef(user?: string): string | undefined {
    return this.getRef("exportplaylist", user);
  }

  private getRef(type: string, user?: string): string | undefined {
    return !this.isDefaultDance(undefined, user)
      ? `/song/${type}?filter=${this.encodedQuery}`
      : undefined;
  }

  public get isRaw(): boolean {
    const action = (this.action ?? "").toLowerCase().replaceAll(" ", "+");
    return action.startsWith("azure+raw") || action === "customsearch";
  }

  public get isAzure(): boolean {
    return (this.action ?? "").toLowerCase().startsWith("azure");
  }

  // Mirrors SongFilter.TargetAction (m4dModels/SongFilter.cs) — raw/advanced Azure
  // search actions (e.g. "azure+raw+") don't have their own route; they're all
  // served by the AzureSearch action.
  public get targetAction(): string {
    return this.isAzure ? "azuresearch" : (this.action ?? defaultAction);
  }

  public get keywordQuery(): KeywordQuery {
    return new KeywordQuery(this.searchString);
  }

  public get danceQuery(): DanceQueryBase {
    return this.isRaw ? new RawDanceQuery(this.dances, this.tags) : new DanceQuery(this.dances);
  }

  /** Every clause of the user cell */
  public get userFilter(): UserFilter {
    return new UserFilter(this.user);
  }

  /** The first clause of the user cell, for callers that only make sense for one user */
  public get userQuery(): UserQuery {
    return this.userFilter.first;
  }

  public get sort(): SongSort {
    return new SongSort(this.sortOrder, this.TextSearch);
  }

  public get tagQuery(): TagQuery {
    return new TagQuery(this.tags);
  }

  public get isEmpty(): boolean {
    return this.isEmptyExcept(["action", "sortOrder", "version"]);
  }

  public get cleanPage(): string {
    return this.page && this.page > 1 ? this.page.toString() : "";
  }

  public get singleDance(): boolean {
    return this.danceQuery.singleDance;
  }

  public isDefault(user?: string): boolean {
    return (
      !this.isRaw &&
      this.isEmptyExcept(["action", "sortOrder", "user", "version"]) &&
      this.isDefaultUser(user)
    );
  }

  public isDefaultDance(danceId?: string, user?: string): boolean {
    return (
      !this.isRaw &&
      this.isEmptyExcept(["action", "dance", "sortOrder", "user", "version"]) &&
      this.isDefaultUser(user) &&
      (!danceId || danceId?.toLowerCase() === this.dances?.toLowerCase())
    );
  }

  public isSimple(user?: string): boolean {
    return (
      !this.isRaw &&
      this.isEmptyExcept([
        "version",
        "action",
        "user",
        "searchString",
        "sortOrder",
        "dances",
        "page",
      ]) &&
      !this.keywordQuery.isLucene &&
      this.danceQuery.isSimple &&
      this.userFilter.isDefault(user) &&
      this.sort.id !== SortOrder.Comments
    );
  }

  public get description(): string {
    // All [dance] songs [containing the text "<SearchString>] [Available on
    //  [Amazon|ITunes|Spotify] [Including tags TI] [Excluding tags TX] [between Tempo Range]
    //  [[not] (liked|disliked|edited) by user] sorted by [Sort Order] from [High|low] to [low|high]

    return this.isRaw
      ? (this.purchase ?? "Raw Search")
      : `All${this.describePart(this.danceQuery.description)}` +
          `${this.describePart(this.describeKeywords)}` +
          `${this.describePart(this.describePurchase)}` +
          `${this.describePart(this.describeExcludePurchase)}` +
          `${this.describePart(this.tagQuery.description)}` +
          `${this.describePart(this.describeTempo)}` +
          `${this.describePart(this.describeLength)}` +
          `${this.describePart(this.userFilter.describe(this.trivialUser))}` +
          `${this.describePart(this.describeComments)}` +
          `${this.describePart(this.describeSort)}.` +
          this.describeScopeDance;
  }

  /** Nothing but dances and the user cell to describe, as SongFilter.Description reads it */
  private get trivialUser(): boolean {
    return this.isEmptyExcept(["action", "dances", "sortOrder", "user", "version"]);
  }

  public extractDefault(user?: string): SongFilter {
    const filter = new SongFilter();
    filter.action = this.action;
    filter.sortOrder = this.sortOrder;
    if (this.isDefaultUser(user)) {
      filter.user = this.user;
    }
    return filter;
  }

  public changeSort(order: string): SongFilter {
    const clone = this.clone();
    clone.sortOrder = this.sort.change(order).query;
    return clone;
  }

  public get url(): string {
    return `/song/${this.targetAction}?filter=${this.encodedQuery}`;
  }

  private describePart(part: string | undefined): string {
    return part ? ` ${part}` : "";
  }

  private get describeKeywords(): string {
    return this.keywordQuery.description;
  }

  private get describePurchase(): string {
    const services = this.namesFromServiceFilter(SongFilter.splitPurchase(this.purchase).include);
    if (!services.length) {
      return "";
    }

    return `available on ${services.join(" or ")}`;
  }

  private get describeExcludePurchase(): string {
    const services = this.namesFromServiceFilter(SongFilter.splitPurchase(this.purchase).exclude);
    if (!services.length) {
      return "";
    }

    return `not available on ${services.join(" or ")}`;
  }

  // PurchaseInfo.NamesFromFilter only knows the storefronts that have real purchase
  // links (Amazon/ITunes/Spotify). ISRC is a filter-only, admin-only service with no
  // storefront, so it's layered on here rather than added to that shared enum.
  private namesFromServiceFilter(filter: string | undefined): string[] {
    const services = PurchaseInfo.NamesFromFilter(filter);
    if (filter?.toUpperCase().includes("R")) {
      services.push("ISRC");
    }
    return services;
  }

  // The dance whose tempo/rating fields are in effect - either because exactly one
  // (non-group) dance is selected, or because one of several selected dances is explicitly
  // marked as the scope dance (DanceQueryBase.primaryDanceId). Mirrors SongFilter.SingleDanceId
  // (m4dModels/SongFilter.cs).
  private get scopeDanceName(): string | undefined {
    if (this.singleDance) {
      return this.danceQuery.dances[0]?.name;
    }
    const primaryId = this.danceQuery.primaryDanceId;
    return primaryId ? this.danceQuery.database.fromId(primaryId)?.name : undefined;
  }

  private get describeTempo(): string {
    const qualifier = this.scopeDanceName ? `for ${this.scopeDanceName} ` : "";
    if (this.tempoMin && this.tempoMax) {
      return `having ${qualifier}tempo between ${this.tempoMin} and ${this.tempoMax} beats per minute`;
    } else if (this.tempoMin) {
      return `having ${qualifier}tempo greater than ${this.tempoMin} beats per minute`;
    } else if (this.tempoMax) {
      return `having ${qualifier}tempo less than ${this.tempoMax} beats per minute`;
    } else {
      return "";
    }
  }

  private get describeLength(): string {
    if (this.lengthMin && this.lengthMax) {
      return `having length between ${this.lengthMin} and ${this.lengthMax} seconds`;
    } else if (this.lengthMin) {
      return `having length greater than ${this.lengthMin} seconds`;
    } else if (this.lengthMax) {
      return `having length less than ${this.lengthMax} seconds`;
    } else {
      return "";
    }
  }

  private get describeComments(): string {
    return this.sort.id === SortOrder.Comments ? "including only songs with comments" : "";
  }

  private get describeSort(): string {
    return this.sort.description;
  }

  // Only called out when a scope dance is explicitly picked among several selected dances -
  // the implicit single-dance case is already obvious from the "All X songs" prefix (guarded
  // by !this.singleDance), and describeTempo already names it when a tempo range is set
  // (guarded by !tempoMin/!tempoMax), so this only fills the gap for an unscoped rating/tempo
  // sort with 2+ dances selected. Mirrors the equivalent block in SongFilter.Description
  // (m4dModels/SongFilter.cs).
  private get describeScopeDance(): string {
    if (this.singleDance || this.tempoMin || this.tempoMax) {
      return "";
    }
    const primaryId = this.danceQuery.primaryDanceId;
    if (!primaryId) {
      return "";
    }
    const resolvedId = this.sort.resolvedId;
    if (resolvedId !== SortOrder.Dances && resolvedId !== SortOrder.Tempo) {
      return "";
    }
    const name = this.danceQuery.database.fromId(primaryId)?.name;
    return name ? ` Using ${name} for rating and tempo.` : "";
  }

  private isDefaultUser(user?: string): boolean {
    return this.userFilter.isDefault(user);
  }

  /**
   * Extract the family tag from the filter's dance query (e.g., "CHA|+International:Style" -> "International")
   * Returns undefined if no family tag is present or if the family is not a valid styleFamily for the dance
   */
  public get familyTag(): string | undefined {
    const danceQuery = this.danceQuery;
    if (!danceQuery || !danceQuery.singleDance) {
      return undefined;
    }

    // Get the first (and only) dance query item
    const items = danceQuery.danceQueryItems;
    if (items.length !== 1) {
      return undefined;
    }

    const item = items[0];
    const tagQuery = item?.tagQuery;
    if (!tagQuery || !tagQuery.hasTags) {
      return undefined;
    }

    // Get Style tags from Adds (which strips + prefix, so we get unqualified values)
    const styleTags = tagQuery.tagList.Adds.filter((tag) => tag.category === "Style");
    if (styleTags.length === 0) {
      return undefined;
    }

    const styleValue = styleTags[0]?.value;
    if (!styleValue) {
      return undefined;
    }

    // Only return the style tag if it's a valid styleFamily for this dance
    // This ensures we only auto-apply family tags (International, American, Country)
    // and not other style tags
    const danceId = item.dance.id;
    const styleFamilies = this.danceQuery.database.getStyleFamilies(danceId);
    if (styleFamilies.includes(styleValue)) {
      return styleValue;
    }

    return undefined;
  }

  private isEmptyExcept(properties: string[]): boolean {
    for (const key in this) {
      if (properties.includes(key)) {
        continue;
      }
      if (this[key]) {
        return false;
      }
    }
    return true;
  }

  private encode(s: string | undefined): string {
    return s ? s.replace(/-/g, "\\-") : "";
  }

  private trimEnd(s: string, charlist: string): string {
    return s.replace(new RegExp("[" + charlist + "]+$"), "");
  }
}
