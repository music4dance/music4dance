import type { ConditionKind } from "./ConditionKind";
import type { QueryCondition } from "./QueryNode";
import { orList } from "./QueryText";

const names = new Map([
  ["S", "Spotify"],
  ["I", "iTunes"],
  ["A", "Amazon"],
  ["R", "ISRC"],
]);

/** Available on any of these music services, by letter: `on:S;I` */
export class ServiceKind implements ConditionKind {
  public readonly name = "on";
  public readonly options = [];
  public readonly takesAlternatives = true;

  public canonical(value: string): string | undefined {
    const letter = value.trim().toUpperCase();
    return names.has(letter) ? letter : undefined;
  }

  public phrase(condition: QueryCondition): string {
    const services = condition.values.map((v) => names.get(v) ?? v);
    return `${condition.negated ? "not " : ""}available on ${orList(services)}`;
  }
}
