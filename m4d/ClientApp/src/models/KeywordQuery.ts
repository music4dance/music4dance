// A field's value runs to the first unescaped ")". Values escape \, ( and ) so that a name like
// "Earth, Wind & Fire (Remix)" round-trips; the server escapes the rest before searching.
const regex = /(?<field>Artist|Title|Albums):\((?<search>(?:\\.|[^\\)])*)\)/g;
const escapeGrouping = (value: string): string => value.replace(/[\\()]/g, "\\$&");
const unescape = (value: string): string => value.replace(/\\(.)/g, "$1");

/** Text and the field it's for */
export interface KeywordClause {
  field: string;
  value: string;
}

export class KeywordQuery {
  /** The part of a search that isn't for one field */
  public static readonly Everywhere = "Everywhere";

  /**
   * The query for these parts: a simple one, which matches any of its words, when there's only
   * Everywhere, or else allWords.
   */
  public static fromParts(parts: Map<string, string>): KeywordQuery {
    const clauses = [...parts].map(([field, value]) => ({ field, value }));
    return clauses.some((c) => c.value?.trim() && c.field !== KeywordQuery.Everywhere)
      ? KeywordQuery.allWords(clauses)
      : new KeywordQuery(parts.get(KeywordQuery.Everywhere));
  }

  /** The query for songs that have all the words of every part where it looks for them */
  public static allWords(parts: KeywordClause[]): KeywordQuery {
    const used = parts.filter((p) => p.value?.trim());
    const everywhere = used.filter((p) => p.field === KeywordQuery.Everywhere);
    const fields = used.filter((p) => p.field !== KeywordQuery.Everywhere);
    return new KeywordQuery(
      "`" +
        [
          ...fields.map((p) => `${p.field}:(${escapeGrouping(p.value)})`),
          ...everywhere.map((p) => p.value),
        ].join(" "),
    );
  }

  public constructor(s?: string) {
    this.data = s ?? "";
  }

  public get isLucene(): boolean {
    return this.data.startsWith("`");
  }

  public get search(): string {
    return this.isLucene ? this.data.substring(1) : this.data;
  }

  public get query(): string {
    return this.data;
  }

  public update(part: string, value: string): KeywordQuery {
    const parts = this.fields;
    if (value?.trim()) {
      parts.set(part, value);
    } else {
      parts.delete(part);
    }
    return KeywordQuery.fromParts(parts);
  }

  public get description(): string {
    if (this.data === "") {
      return "";
    }

    if (!this.isLucene) {
      return `containing the text "${this.data}"`;
    }

    const fields = this.fields;
    const all = fields.get("Everywhere");
    fields.delete("Everywhere");

    if (all && fields.size === 0) {
      return `containing the text "${all}"`;
    }

    let result = "where";
    let first = true;
    if (all) {
      result = `containing the text "${all}" anywhere`;
      first = false;
    }

    fields.forEach((value, key) => {
      if (!first) {
        result += " and";
      }
      result += ` ${key.toLowerCase()} contains "${value}"`;
      first = false;
    });

    return result;
  }

  public getField(field: string): string {
    return this.fields.get(field) ?? "";
  }

  /**
   * The text by the field it's for, Everywhere last. Unlike getField, a repeated field
   * (`Artist:(Ricky) Artist:(Martin)`) keeps every clause.
   */
  public get clauses(): KeywordClause[] {
    const fields = this.isLucene ? [...this.search.matchAll(regex)] : [];
    const everywhere = this.isLucene ? this.search.replaceAll(regex, "") : this.data;
    return [
      ...fields.map((m) => ({
        field: m.groups?.field ?? "",
        value: unescape(m.groups?.search ?? "").trim(),
      })),
      { field: KeywordQuery.Everywhere, value: everywhere.trim() },
    ].filter((c) => c.value);
  }

  private get fields(): Map<string, string> {
    const search = this.search;
    const matches = search.matchAll(regex);
    const result = new Map<string, string>();
    for (const match of matches) {
      result.set(match.groups?.field ?? "", unescape(match.groups?.search ?? ""));
    }
    // Only field values are escaped (fromParts), so the rest is taken as written
    const all = search.replaceAll(regex, "").trim();
    if (all) {
      result.set("Everywhere", all);
    }
    return result;
  }

  private data: string;
}
