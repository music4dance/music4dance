import { findConditionKind } from "./ConditionKinds";
import {
  maxQueryConditions,
  maxQueryDepth,
  QueryCondition,
  QueryFormatError,
  QueryGroup,
  type GroupMode,
  type QueryNode,
} from "./QueryNode";

/**
 * Reads the text of a search tree:
 *
 *     group     = ("all" | "any" | "none") "(" [ node *( "," node ) ] ")"
 *     node      = group | condition
 *     condition = [ "!" ] kind *( "." option ) ":" value *( ";" value )
 *
 * A backslash escapes `\ , ; ( )` in a value. Strict, so that nothing in a search is ever ignored,
 * and total: any string gives a tree or a QueryFormatError. Mirrors m4dModels/Query/QueryParser.cs.
 */
export function parseQueryGroup(text: string): QueryGroup {
  const parser = new QueryParser(text);
  return parser.readRoot();
}

class QueryParser {
  private position = 0;
  private conditions = 0;

  public constructor(private readonly text: string) {}

  public readRoot(): QueryGroup {
    const root = this.readNode(1);
    if (!(root instanceof QueryGroup)) {
      throw this.error("Expected a group");
    }
    if (!this.atEnd) {
      throw this.error("Unexpected text");
    }
    return root;
  }

  private get atEnd(): boolean {
    return this.position >= this.text.length;
  }

  private error(message: string): QueryFormatError {
    return new QueryFormatError(`${message} at ${this.position}`);
  }

  private accept(character: string): boolean {
    if (this.text[this.position] !== character) {
      return false;
    }
    this.position += 1;
    return true;
  }

  private readWord(): string {
    const letters = /[a-z]*/iy;
    letters.lastIndex = this.position;
    const word = letters.exec(this.text)?.[0] ?? "";
    this.position += word.length;
    return word.toLowerCase();
  }

  private readNode(depth: number): QueryNode {
    const negated = this.accept("!");
    const word = this.readWord();
    return !negated && this.accept("(")
      ? this.readGroup(word, depth)
      : this.readCondition(word, negated);
  }

  private readGroup(word: string, depth: number): QueryGroup {
    if (!isGroupMode(word)) {
      throw this.error("Unknown group");
    }
    if (depth > maxQueryDepth) {
      throw this.error("Too many levels of groups");
    }
    if (this.accept(")")) {
      return new QueryGroup(word);
    }

    const children: QueryNode[] = [];
    do {
      children.push(this.readNode(depth + 1));
    } while (this.accept(","));

    if (!this.accept(")")) {
      throw this.error("Expected , or )");
    }
    return new QueryGroup(word, ...children);
  }

  private readCondition(word: string, negated: boolean): QueryCondition {
    const kind = findConditionKind(word);
    if (!kind) {
      throw this.error("Unknown condition");
    }

    this.conditions += 1;
    if (this.conditions > maxQueryConditions) {
      throw this.error("Too many conditions");
    }

    const options: string[] = [];
    while (this.accept(".")) {
      options.push(this.readWord());
    }
    if (!this.accept(":")) {
      throw this.error("Expected :");
    }

    const values: string[] = [];
    do {
      values.push(this.readValue());
    } while (this.accept(";"));

    const condition = this.build(() => new QueryCondition(kind, values, options, negated));
    // Once each and in order, so a condition has one spelling
    if (condition.options.join() !== options.join()) {
      throw this.error("Options out of order");
    }
    return condition;
  }

  private build(create: () => QueryCondition): QueryCondition {
    try {
      return create();
    } catch (e) {
      throw e instanceof QueryFormatError ? this.error(e.message) : e;
    }
  }

  private readValue(): string {
    const run = /(?:\\[^]|[^\\,;()])*/y;
    run.lastIndex = this.position;
    const value = run.exec(this.text)?.[0] ?? "";
    this.position += value.length;
    // A value is always followed by something, if only the group's )
    if (this.atEnd || ["(", "\\"].includes(this.text[this.position]!)) {
      throw this.error(this.atEnd ? "Unexpected end" : "Unexpected (");
    }
    return value.replace(/\\([^])/g, "$1");
  }
}

const isGroupMode = (word: string): word is GroupMode => ["all", "any", "none"].includes(word);
