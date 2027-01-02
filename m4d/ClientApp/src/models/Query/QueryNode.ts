import type { ConditionKind } from "./ConditionKind";
import { escapeValue } from "./QueryText";

/** How the children of a QueryGroup combine */
export type GroupMode = "all" | "any" | "none";

/** A search that can't be read: the one error any bad v3 text gives */
export class QueryFormatError extends Error {}

/** The most levels of groups, the outer one included */
export const maxQueryDepth = 4;

export const maxQueryConditions = 40;

/**
 * A search as a tree: groups of conditions. `toString()` is its text in a v3 filter, and since a
 * condition has one spelling, two trees are the same search row for row when their text is the
 * same. Mirrors m4dModels/Query/QueryNode.cs; song-queries.json holds the cases both sides test.
 * See architecture/plans/search-builder.md.
 */
export type QueryNode = QueryGroup | QueryCondition;

/** Conditions and groups that count together: all of them, any of them, or none */
export class QueryGroup {
  public readonly children: readonly QueryNode[];

  public constructor(
    public readonly mode: GroupMode,
    ...children: readonly QueryNode[]
  ) {
    this.children = children;
  }

  public get depth(): number {
    return 1 + Math.max(0, ...this.children.map((c) => c.depth));
  }

  public get conditionCount(): number {
    return this.children.reduce((sum, c) => sum + c.conditionCount, 0);
  }

  /** False for a tree whose text would be refused as too big */
  public get isWithinLimits(): boolean {
    return this.depth <= maxQueryDepth && this.conditionCount <= maxQueryConditions;
  }

  /**
   * The same search without what makes no difference to it: empty groups are dropped, a group of
   * one is unwrapped, and a group is merged into a parent with the same rule. The order stays,
   * since it's what the user sees.
   */
  public simplify(): QueryGroup {
    return asGroup(simplify(this));
  }

  /**
   * The same search with every "none" and "not" pushed down to the conditions, so only all and any
   * are left and what "not" means is up to each kind of condition. Simplified too.
   */
  public pushNegation(): QueryGroup {
    return asGroup(simplify(push(this.simplify(), false)));
  }

  public toString(): string {
    return `${this.mode}(${this.children.join(",")})`;
  }
}

/**
 * One condition: a kind, the options that change how it matches, and its values, any of which is
 * enough. The values are in their one spelling, and one that the kind can't use throws
 * QueryFormatError, so every condition can be searched for.
 */
export class QueryCondition {
  public readonly depth = 0;
  public readonly conditionCount = 1;

  /** In the order of `kind.options` */
  public readonly options: readonly string[];
  public readonly values: readonly string[];

  public constructor(
    public readonly kind: ConditionKind,
    values: readonly string[],
    options: readonly string[] = [],
    public readonly negated = false,
  ) {
    if (options.some((o) => !kind.options.includes(o))) {
      throw new QueryFormatError(`Unknown option for ${kind.name}`);
    }
    if (!values.length || (values.length > 1 && !kind.takesAlternatives)) {
      throw new QueryFormatError(`Wrong number of values for ${kind.name}`);
    }
    const canonical = values.map((v) => kind.canonical(v));
    if (!canonical.every((v) => v !== undefined)) {
      throw new QueryFormatError(`Not a value for ${kind.name}`);
    }
    this.options = kind.options.filter((o) => options.includes(o));
    this.values = [...new Set(canonical)];
  }

  public negate(): QueryCondition {
    return new QueryCondition(this.kind, this.values, this.options, !this.negated);
  }

  /** What it says about a song, to follow "songs": "not tagged Holiday" */
  public get phrase(): string {
    return this.kind.phrase(this);
  }

  public toString(): string {
    const name = [this.kind.name, ...this.options].join(".");
    return `${this.negated ? "!" : ""}${name}:${this.values.map(escapeValue).join(";")}`;
  }
}

function asGroup(node: QueryNode | undefined): QueryGroup {
  if (node instanceof QueryGroup) {
    return node;
  }
  return node ? new QueryGroup("all", node) : new QueryGroup("all");
}

function simplify(node: QueryNode): QueryNode | undefined {
  if (!(node instanceof QueryGroup)) {
    return node;
  }

  // "None of (any of (a; b); c)" is "none of (a; b; c)"
  const merges = node.mode === "all" ? "all" : "any";
  const children = node.children
    .map(simplify)
    .filter((c) => c !== undefined)
    .flatMap((c) => (c instanceof QueryGroup && c.mode === merges ? c.children : [c]));
  const only = children.length === 1 ? children[0] : undefined;
  if (only) {
    return node.mode === "none" ? negate(only) : only;
  }
  return children.length ? new QueryGroup(node.mode, ...children) : undefined;
}

function negate(node: QueryNode): QueryNode {
  if (!(node instanceof QueryGroup)) {
    return node.negate();
  }
  if (node.mode !== "none") {
    return new QueryGroup("none", node);
  }
  const only = node.children.length === 1 ? node.children[0] : undefined;
  return only ?? new QueryGroup("any", ...node.children);
}

function push(node: QueryNode, isNegated: boolean): QueryNode {
  if (!(node instanceof QueryGroup)) {
    return isNegated ? node.negate() : node;
  }
  // "None of" is "any of", negated
  const negated = isNegated !== (node.mode === "none");
  return new QueryGroup(
    (node.mode === "all") !== negated ? "all" : "any",
    ...node.children.map((c) => push(c, negated)),
  );
}
