import type { ConditionKind } from "./ConditionKind";
import { DanceKind } from "./DanceKind";
import { LengthKind, TempoKind } from "./RangeKinds";
import { ServiceKind } from "./ServiceKind";
import { TagKind } from "./TagKind";
import { UserKind } from "./UserKind";
import { WordsKind } from "./WordsKind";

export const ConditionKinds = {
  Dance: new DanceKind(),
  Words: new WordsKind(),
  Tag: new TagKind(),
  Tempo: new TempoKind(),
  Length: new LengthKind(),
  Service: new ServiceKind(),
  User: new UserKind(),
};

/** The kind with this name in a v3 filter */
export function findConditionKind(name: string): ConditionKind | undefined {
  return Object.values<ConditionKind>(ConditionKinds).find((k) => k.name === name);
}
