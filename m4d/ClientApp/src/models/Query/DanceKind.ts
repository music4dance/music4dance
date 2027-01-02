import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import type { NamedObject } from "../DanceDatabase/NamedObject";
import { DanceQueryItem } from "../DanceQueryItem";
import { TagCategory } from "../Tag";
import type { ConditionKind } from "./ConditionKind";
import type { QueryCondition } from "./QueryNode";
import { QueryRange } from "./QueryRange";
import { orList } from "./QueryText";
import { describeTempo } from "./RangeKinds";
import { canonicalTag, isInCategory, tagLabel } from "./TagKind";

/**
 * One dance or dance group in a dance condition: a DanceQueryItem (the dance and its votes), the
 * tempo it's danced at on the song, and the tags that dance has to have (`+Traditional:Style`) or
 * not have (`-Modern:Style`). Written `SLS+2@180..200|+Traditional:Style`.
 */
export class DanceValue {
  public constructor(
    public readonly danceId: string,
    public readonly threshold: number = 1,
    public readonly tempo?: QueryRange,
    public readonly tags: readonly string[] = [],
  ) {}

  /** Undefined when it isn't one, or names a dance the site doesn't know */
  public static parse(value: string): DanceValue | undefined {
    const match = /^([^|@]*)(?:@([^|]*))?(?:\|([^]*))?$/.exec(value.trim());
    const item = match?.[1] ?? "";
    if (!match || !DanceQueryItem.isValidValue(item)) {
      return undefined;
    }

    const tempo = match[2] === undefined ? undefined : QueryRange.parse(match[2]);
    const tags = (match[3]?.split("|") ?? []).map(canonicalDanceTag);
    // The * marker is v2's: a tempo or a sort here names its dance instead. An item takes anything
    // left over as tags
    const parsed = DanceQueryItem.fromValue(item);
    if (
      (match[2] !== undefined && !tempo) ||
      !tags.every((t) => t !== undefined) ||
      parsed.primary ||
      parsed.tags?.trim()
    ) {
      return undefined;
    }
    return new DanceValue(parsed.id, parsed.threshold, tempo, [...new Set(tags)].sort());
  }

  public get dance(): NamedObject | undefined {
    return safeDanceDatabase().fromId(this.danceId);
  }

  public toString(): string {
    const item = new DanceQueryItem({ id: this.danceId, threshold: this.threshold });
    return [`${item}${this.tempo ? `@${this.tempo}` : ""}`, ...this.tags].join("|");
  }
}

/** Danced as any of these dances or dance groups: `dance:SLS;CHA` */
export class DanceKind implements ConditionKind {
  public readonly name = "dance";
  public readonly options = [];
  public readonly takesAlternatives = true;

  public canonical(value: string): string | undefined {
    return DanceValue.parse(value)?.toString();
  }

  public dances(condition: QueryCondition): DanceValue[] {
    return condition.values.map((v) => DanceValue.parse(v)).filter((d) => d !== undefined);
  }

  public phrase(condition: QueryCondition): string {
    const dances = this.dances(condition);
    const names = dances.map((d) => {
      const limits = describeLimits(d);
      // One tempo or vote can follow a dance on its own. Anything else needs the brackets, to tell
      // it from the next dance and the next row
      const alone = dances.length === 1 && limits.length === 1 && !d.tags.length;
      const text = alone ? limits[0] : `(${limits.join(", ")})`;
      return `${d.dance?.name}${limits.length ? ` ${text}` : ""}`;
    });
    return `${condition.negated ? "not " : ""}danced as ${orList(names)}`;
  }
}

function describeLimits(dance: DanceValue): string[] {
  const votes = Math.abs(dance.threshold);
  return [
    ...(dance.tempo ? [`at ${describeTempo(dance.tempo)}`] : []),
    ...(dance.threshold === 1
      ? []
      : [
          `with at ${dance.threshold > 0 ? "least" : "most"} ${votes} ${votes === 1 ? "vote" : "votes"}`,
        ]),
    ...dance.tags.map((t) => `${t[0] === "-" ? "not " : ""}tagged ${tagLabel(t.substring(1))}`),
  ];
}

// The index has no musical genres for a dance, so that isn't something to search for
function canonicalDanceTag(tag: string): string | undefined {
  const canonical = /^[+-]/.test(tag) ? canonicalTag(tag.substring(1)) : undefined;
  return canonical && !isInCategory(canonical, TagCategory.Music)
    ? `${tag[0]}${canonical}`
    : undefined;
}
