import type { ConditionKind } from "./ConditionKind";
import type { QueryCondition } from "./QueryNode";
import { orList } from "./QueryText";

const fields = ["title", "artist", "album"];

export const allWords = "all";

/**
 * Text in the title, artist or album. Any of the words in any of the fields, unless the options say
 * all of the words (`words.all:moon river`) or name the fields (`words.title.artist:moon`).
 */
export class WordsKind implements ConditionKind {
  public readonly name = "words";
  public readonly options = [allWords, ...fields];
  public readonly takesAlternatives = true;

  public canonical(value: string): string | undefined {
    return value.trim() || undefined;
  }

  public phrase(condition: QueryCondition): string {
    const text = orList(condition.values.map((v) => `"${v}"`));
    if (!condition.options.length) {
      return `${condition.negated ? "not " : ""}matching ${text}`;
    }

    const named = condition.options.filter((o) => o !== allWords);
    // One word is the same asked either way
    const any = !condition.options.includes(allWords) && condition.values.some((v) => /\s/.test(v));
    return (
      `${condition.negated ? "without" : "with"} ${any ? "any word of " : ""}${text} ` +
      `in the ${orList(named.length ? named : fields)}`
    );
  }
}
