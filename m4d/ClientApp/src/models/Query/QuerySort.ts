import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { DanceGroup } from "../DanceDatabase/DanceGroup";
import { SongSort, SortOrder } from "../SongSort";

const orders = Object.values(SortOrder).filter((o) => o !== SortOrder.Default);

/**
 * A v3 filter's sort: a SongSort that can also name the dance whose rating or tempo it goes by,
 * which v2 does with its `*` marker. Written `Title_desc`, `Dances@SLS`, `Tempo@SLS_desc`.
 */
export class QuerySort {
  public constructor(
    public readonly id: SortOrder,
    public readonly danceId?: string,
    public readonly descending = false,
  ) {}

  /** Whether a dance can be named: a rating or a tempo is one of a dance's, too */
  public static takesDance(id: SortOrder): boolean {
    return id === SortOrder.Dances || id === SortOrder.Tempo;
  }

  /** Undefined when it isn't one, or names a sort or a dance the site doesn't know */
  public static parse(text: string): QuerySort | undefined {
    const match = /^([a-z]+)(?:@([a-z0-9]+))?(_desc)?$/i.exec(text);
    const id = orders.find((o) => o.toLowerCase() === match?.[1]?.toLowerCase());
    if (!match || !id) {
      return undefined;
    }

    // The best match first is the only way round that one goes
    const descending = !!match[3] && id !== SortOrder.Match;
    if (!match[2]) {
      return new QuerySort(id, undefined, descending);
    }

    const dance = safeDanceDatabase().fromId(match[2].toUpperCase());
    return !dance || DanceGroup.isGroup(dance) || !QuerySort.takesDance(id)
      ? undefined
      : new QuerySort(id, dance.id, descending);
  }

  /** The same sort without a dance of its own */
  public get withoutDance(): QuerySort {
    return new QuerySort(this.id, undefined, this.descending);
  }

  public get description(): string {
    if (this.id === SortOrder.Match) {
      return "Sorted by Closest Match.";
    }
    const sort = new SongSort(this.withoutDance.toString());
    const dance = this.danceId ? ` for ${safeDanceDatabase().fromId(this.danceId)?.name}` : "";
    return `Sorted by ${sort.friendlyName}${dance} from ${sort.directionDescription}.`;
  }

  public toString(): string {
    return `${this.id}${this.danceId ? `@${this.danceId}` : ""}${this.descending ? "_desc" : ""}`;
  }
}
