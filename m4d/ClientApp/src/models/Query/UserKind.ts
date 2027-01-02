import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { UserQuery } from "../UserQuery";
import type { ConditionKind } from "./ConditionKind";
import type { QueryCondition } from "./QueryNode";

const pattern = /^([^|]+)\|([lhadxtr])(?::([^]+))?$/i;

/**
 * What a user has done with the song: a UserQuery without its sign, such as `user:me|l` or
 * `user:me|t:Flop:Other:CHA\,RMB`. Unlike v2's clause, a vote always names its dances, and one the
 * site doesn't know is refused.
 */
export class UserKind implements ConditionKind {
  public readonly name = "user";
  public readonly options = [];
  public readonly takesAlternatives = true;

  public canonical(value: string): string | undefined {
    const match = pattern.exec(value.trim());
    const user = match?.[1]?.trim().toLowerCase();
    const modifier = match?.[2]?.toLowerCase();
    if (!user || !modifier) {
      return undefined;
    }
    const argument = canonicalArgument(modifier, match?.[3]);
    return argument === undefined
      ? undefined
      : `${user}|${modifier}${argument ? ":" : ""}${argument}`;
  }

  // "Not A or B" would leave it open whether the "not" covers B, so each says its own
  public phrase(condition: QueryCondition): string {
    return condition.values
      .map((v) => {
        const clause = userClause(v);
        return (clause.isList ? "" : "that ") + clause.phraseFor(condition.negated);
      })
      .join(condition.negated ? " and " : " or ");
  }
}

/** A value as the clause it is */
export function userClause(value: string, include = true): UserQuery {
  const match = pattern.exec(value);
  const argument = match?.[3] ? `:${UserQuery.escapeArgument(match[3])}` : "";
  return new UserQuery(`${include ? "+" : "-"}${match?.[1]}|${match?.[2]}${argument}`);
}

function canonicalArgument(modifier: string, argument?: string): string | undefined {
  switch (modifier) {
    case "d":
    case "x":
      return voteArgument(argument);
    case "t":
    case "r":
      return tagArgument(argument);
    default:
      return argument === undefined ? "" : undefined;
  }
}

function voteArgument(argument = ""): string | undefined {
  const ids = argument.split(",").map((id) => id.trim().toUpperCase());
  return ids.every((id) => safeDanceDatabase().fromId(id))
    ? UserQuery.danceArgument([...new Set(ids)])
    : undefined;
}

// A dance the site doesn't know is fine here: nothing matches it, as in v2
function tagArgument(argument?: string): string | undefined {
  const tag = UserQuery.tagArgument(argument);
  return tag?.songOnly
    ? `${tag.tag}:${UserQuery.SongScope}`
    : tag && UserQuery.tagClauseArgument(tag.tag, [...new Set(tag.danceIds)]);
}
