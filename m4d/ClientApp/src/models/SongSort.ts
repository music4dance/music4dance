export enum SortOrder {
  Title = "Title",
  Artist = "Artist",
  Dances = "Dances",
  Tempo = "Tempo",
  Length = "Length",
  Modified = "Modified",
  Created = "Created",
  Edited = "Edited",
  Energy = "Energy",
  Mood = "Mood",
  Beat = "Beat",
  Comments = "Comments",
  Match = "Closest",
  Default = "",
}

const sortOrders = Object.values(SortOrder).filter((o) => o !== SortOrder.Default);

/** The sort with this name, in any case, or undefined when the site doesn't know it */
export function findSortOrder(name?: string): SortOrder | undefined {
  return sortOrders.find((o) => o.toLowerCase() === name?.trim().toLowerCase());
}

export class SongSort {
  public static fromParts(order?: string, direction?: string, hasQuery?: boolean): SongSort {
    const dir = direction?.toLowerCase() === "desc" ? "desc" : undefined;
    return order
      ? direction
        ? new SongSort(order + "_" + dir, hasQuery)
        : new SongSort(order, hasQuery)
      : new SongSort(undefined, hasQuery);
  }

  private data: string;
  private hasQuery: boolean;

  public constructor(query?: string, hasQuery?: boolean) {
    this.data = this.normalize(query);
    this.hasQuery = !!hasQuery;
  }

  public get query(): string {
    return this.data;
  }

  public get id(): string | undefined {
    return this.data ? this.data.split("_")[0] : undefined;
  }

  // The effective sort field, including the default (Dances, or Match when there's a
  // keyword search) applied when no explicit sort is set - unlike `id`, never undefined.
  public get resolvedId(): string {
    return this.computedId;
  }

  // Closest match is the default by name: without a keyword search there's nothing to match, and the
  // server goes by dance rating
  private get computedId(): string {
    return this.id && this.id !== SortOrder.Match
      ? this.id
      : this.hasQuery
        ? SortOrder.Match
        : SortOrder.Dances;
  }

  public get direction(): string {
    return this.data && this.data.endsWith("_desc") ? "desc" : "asc";
  }

  // Clicking the currently-sorted column should flip its direction; clicking a
  // different column should switch to it with the default (ascending) direction.
  public change(order: string): SongSort {
    if (this.id && findSortOrder(order) === this.id) {
      const direction = this.direction === "desc" ? undefined : "desc";
      return SongSort.fromParts(this.id, direction, this.hasQuery);
    } else {
      return new SongSort(order, this.hasQuery);
    }
  }

  public get friendlyName(): string {
    switch (this.computedId) {
      case SortOrder.Dances:
        return "Dance Rating";
      case SortOrder.Modified:
        return "Last Modified";
      case SortOrder.Edited:
        return "Last Edited";
      case SortOrder.Created:
        return "When Added";
      case SortOrder.Match:
        return "Closest Match";
      default:
        return this.computedId;
    }
  }

  public get type(): string {
    switch (this.computedId) {
      case SortOrder.Tempo:
      case SortOrder.Beat:
      case SortOrder.Mood:
      case SortOrder.Energy:
        return "numeric";
      case SortOrder.Modified:
      case SortOrder.Created:
      case SortOrder.Edited:
      case SortOrder.Dances:
        return "";
      default:
        return "alpha";
    }
  }

  public get isChronological(): boolean {
    switch (this.computedId) {
      case SortOrder.Modified:
      case SortOrder.Created:
      case SortOrder.Edited:
      case SortOrder.Comments:
        return true;
      default:
        return false;
    }
  }

  public get description(): string {
    const prefix = `sorted by ${this.friendlyName}`;
    return this.computedId === SortOrder.Match
      ? prefix
      : prefix + ` from ${this.directionDescription}`;
  }

  /** "slowest to fastest". Mirrors SongSort.DirectionDescription on the server */
  public get directionDescription(): string {
    if (this.direction === "asc") {
      switch (this.computedId) {
        case SortOrder.Tempo:
          return "slowest to fastest";
        case SortOrder.Length:
          return "shortest to longest";
        case SortOrder.Modified:
        case SortOrder.Edited:
        case SortOrder.Created:
        case SortOrder.Comments:
          return "newest to oldest";
        case SortOrder.Dances:
          return "most popular to least popular";
        case SortOrder.Beat:
          return "weakest to strongest";
        case SortOrder.Mood:
          return "saddest to happiest";
        case SortOrder.Energy:
          return "lowest to highest";
        default:
          return "A to Z";
      }
    } else {
      switch (this.computedId) {
        case SortOrder.Tempo:
          return "fastest to slowest";
        case SortOrder.Length:
          return "longest to shortest";
        case SortOrder.Modified:
        case SortOrder.Edited:
        case SortOrder.Created:
        case SortOrder.Comments:
          return "oldest to newest";
        case SortOrder.Dances:
          return "least popular to most popular";
        case SortOrder.Beat:
          return "strongest to weakest";
        case SortOrder.Mood:
          return "happiest to saddest";
        case SortOrder.Energy:
          return "highest to lowest";
        default:
          return "Z to A";
      }
    }
  }

  // No sort, or one the site doesn't know, is the default. Mirrors the SongSort constructor on the
  // server
  private normalize(query?: string): string {
    const parts = (query ?? "").split("_").map((p) => p.trim());
    const id = findSortOrder(parts[0]);
    if (!id) {
      return "";
    }

    const descending = parts[1]?.toLowerCase() === "desc";
    // The best match first is the only way round that one goes
    return id + (descending && id !== SortOrder.Match ? "_desc" : "");
  }
}
