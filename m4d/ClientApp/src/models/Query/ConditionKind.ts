import type { QueryCondition } from "./QueryNode";

/**
 * A kind of condition, with everything that's particular to it: what its values are, how they're
 * spelled and how they read. Mirrors m4dModels/Query/ConditionKind.cs.
 */
export interface ConditionKind {
  /** Its name in a v3 filter */
  readonly name: string;

  /** The options it takes, in the order they're written */
  readonly options: readonly string[];

  /** False for a range, which takes one value */
  readonly takesAlternatives: boolean;

  /** The value in its one spelling, or undefined when it isn't a value of this kind */
  canonical(value: string): string | undefined;

  /** What the condition says about a song, to follow "songs" */
  phrase(condition: QueryCondition): string;
}
