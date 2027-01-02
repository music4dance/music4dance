import type { ConditionKind } from "./ConditionKind";
import type { QueryCondition } from "./QueryNode";
import { QueryRange } from "./QueryRange";

/** A range of one of the song's own numbers */
abstract class RangeKind implements ConditionKind {
  public abstract readonly name: string;
  public readonly options = [];
  public readonly takesAlternatives = false;

  public canonical(value: string): string | undefined {
    return QueryRange.parse(value)?.toString();
  }

  public abstract phrase(condition: QueryCondition): string;

  public range(condition: QueryCondition): QueryRange {
    return QueryRange.parse(condition.values[0] ?? "") ?? new QueryRange();
  }
}

/** The song's tempo in beats per minute: `tempo:100..120` */
export class TempoKind extends RangeKind {
  public readonly name = "tempo";

  public phrase(condition: QueryCondition): string {
    const range = this.range(condition);
    if (!condition.negated) {
      return `at ${describeTempo(range)}`;
    }
    // Not "not at", which would sound like it includes songs without a tempo
    if (range.max === undefined) {
      return `slower than ${range.min} BPM`;
    }
    return range.min === undefined
      ? `faster than ${range.max} BPM`
      : `with a tempo ${range.min === range.max ? "other than" : "outside"} ${describeTempo(range)}`;
  }
}

/** The song's length in whole seconds: `length:..240` */
export class LengthKind extends RangeKind {
  public readonly name = "length";

  public override canonical(value: string): string | undefined {
    const range = QueryRange.parse(value);
    return range?.isWhole ? range.toString() : undefined;
  }

  public phrase(condition: QueryCondition): string {
    const range = this.range(condition);
    const text = range.describe(clock, "or longer", "or shorter");
    if (!condition.negated) {
      return `lasting ${text}`;
    }
    if (range.max === undefined) {
      return `lasting less than ${clock(range.min ?? 0)}`;
    }
    return range.min === undefined
      ? `lasting more than ${clock(range.max)}`
      : `with a length ${range.min === range.max ? "other than" : "outside"} ${text}`;
  }
}

/** "84 to 90 BPM", "100 BPM or faster" */
export function describeTempo(range: QueryRange): string {
  return range.min !== undefined && range.max !== undefined
    ? `${range.describe(String, "", "")} BPM`
    : range.describe((n) => `${n} BPM`, "or faster", "or slower");
}

const clock = (seconds: number): string =>
  `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;
