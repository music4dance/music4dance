import { Tag, TagCategory } from "../Tag";
import type { ConditionKind } from "./ConditionKind";
import type { QueryCondition } from "./QueryNode";
import { orList } from "./QueryText";

const categories = [TagCategory.Music, TagCategory.Style, TagCategory.Tempo, TagCategory.Other];

// A tag list reads a leading + - or ^, and any |, as syntax
const pattern = /^([^\s+\-^|:](?:[^|:]*[^\s|:])?)\s*:\s*([a-z]+)$/i;

/** On the song itself, not on one of its dances */
export const songOnly = "song";

/**
 * Tagged with any of these, anywhere on the song or only on the song itself:
 * `tag:Pop:Music;Rock:Music`, `tag.song:Slow:Tempo`
 */
export class TagKind implements ConditionKind {
  public readonly name = "tag";
  public readonly options = [songOnly];
  public readonly takesAlternatives = true;

  public canonical(value: string): string | undefined {
    return canonicalTag(value);
  }

  public phrase(condition: QueryCondition): string {
    const not = condition.negated ? "not " : "";
    const where = condition.options.includes(songOnly) ? " on the song itself" : "";
    return `${not}tagged ${orList(condition.values.map(tagLabel))}${where}`;
  }
}

/**
 * `Value:Category`, or undefined for anything else. The category has to be one the index has a
 * field for. A value may be one the site has never seen, which no song has.
 */
export function canonicalTag(tag: string): string | undefined {
  const match = pattern.exec(tag.trim());
  const category = categories.find((c) => c.toLowerCase() === match?.[2]?.toLowerCase());
  return match?.[1] && category ? Tag.fromParts(match[1], category).key : undefined;
}

/** Whether a canonical tag is in the category */
export const isInCategory = (tag: string, category: TagCategory): boolean =>
  tag.endsWith(`:${category}`);

export const tagLabel = (tag: string): string => Tag.fromString(tag).value;
