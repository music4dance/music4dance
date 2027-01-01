import { jsonMember, jsonObject } from "typedjson";
import type { NamedObject } from "./DanceDatabase/NamedObject";
import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { TagQuery } from "./TagQuery";

const primaryMarker = "*";

const regex = /^([a-zA-Z0-9]+)(\*)?([a-zA-Z0-9]+)?([+-]?)(\d*)\|?(.*)?$/;

// The most the server can read, which it takes any bigger number for
const maxThreshold = 2147483647;

@jsonObject
export class DanceQueryItem {
  @jsonMember(String) public id!: string;
  @jsonMember(Number) public threshold!: number;
  @jsonMember(String) public tags?: string;
  // Marks this dance as the explicit target for dance-rating sort, tempo sort, and the
  // tempo range filter when more than one dance is selected - see DanceQuery.primaryDanceId.
  @jsonMember(Boolean) public primary?: boolean;
  // Only meaningful when id refers to a DanceGroup: a group has no per-dance rating/tempo
  // fields of its own, so the marker must name which member dance to actually use. Undefined
  // for a marked plain dance (it's simply its own target). See DanceQuery.primaryDanceId.
  @jsonMember(String) public primaryTargetId?: string;

  public static fromValue(value: string): DanceQueryItem {
    const match = value.match(regex);
    if (!match) {
      throw new Error(`Invalid value format: ${value}`);
    }

    const dance = DanceQueryItem.findDance(match[1]);
    if (!dance) {
      throw new Error(`Couldn't find dance ${match[1]}`);
    }

    const weight = match[5] ? Math.min(parseInt(match[5]), maxThreshold) : 1;
    const tags = match[6] ?? undefined;

    return new DanceQueryItem({
      id: dance.id,
      primary: match[2] === primaryMarker ? true : undefined,
      primaryTargetId: match[3] ? match[3] : undefined,
      threshold: match[4] === "-" ? -weight : weight,
      tags: tags ? tags : undefined,
    });
  }

  /** True when fromValue would succeed. Mirrors DanceQueryItem.IsValidValue on the server */
  public static isValidValue(value: string): boolean {
    return !!DanceQueryItem.findDance(value.match(regex)?.[1]);
  }

  // In any case, as on the server
  private static findDance(id: string = ""): NamedObject | undefined {
    const dances = safeDanceDatabase();
    return dances.fromId(id) ?? dances.fromId(id.toUpperCase());
  }

  public constructor(init?: Partial<DanceQueryItem>) {
    Object.assign(this, init);
  }

  public get dance(): NamedObject {
    return safeDanceDatabase().fromId(this.id)!;
  }

  public get tagQuery(): TagQuery | undefined {
    if (this.tags && this.tags.length > 0) {
      return new TagQuery(this.tags);
    }
    return undefined;
  }

  public get value(): string {
    return this.toString();
  }

  public toString(): string {
    const marker = this.primary ? primaryMarker + (this.primaryTargetId ?? "") : "";
    const baseStr = `${this.id}${marker}${this.threshold !== 1 ? (this.threshold < 0 ? "-" : "+") + Math.abs(this.threshold) : ""}`;
    if (this.tags && this.tags.length > 0) {
      return `${baseStr}|${this.tags}`;
    }
    return baseStr;
  }

  public get description(): string {
    const modifiers = [];
    if (this.threshold !== 1) {
      modifiers.push(
        this.threshold > 0 ? `at least ${this.threshold}` : `at most ${Math.abs(this.threshold)}`,
      );
    }
    if (this.tagQuery?.hasTags) {
      modifiers.push(this.tagQuery.description);
    }
    let desc = this.dance.name;
    if (modifiers.length > 0) {
      desc = `${desc} (${modifiers.join(", ")})`;
    }
    return desc;
  }

  public get shortDescription(): string {
    const modifiers = [];
    if (this.threshold !== 1) {
      modifiers.push(`${this.threshold > 0 ? ">=" : "<="}${Math.abs(this.threshold)}`);
    }
    if (this.tagQuery?.hasTags) {
      modifiers.push(this.tagQuery.shortDescription);
    }
    let desc = this.dance.name;
    if (modifiers.length > 0) {
      desc = `${desc} (${modifiers.join(", ")})`;
    }
    return desc;
  }
}
