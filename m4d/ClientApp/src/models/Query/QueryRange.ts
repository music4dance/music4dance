const pattern = /^(\d{1,6}(?:\.\d{1,6})?)?\.\.(\d{1,6}(?:\.\d{1,6})?)?$/;

/** A range that may be open at either end: `84..90`, `100..`, `..240` */
export class QueryRange {
  public constructor(
    public readonly min?: number,
    public readonly max?: number,
  ) {}

  /** The range, or undefined when it isn't one (no ends, or the wrong way round) */
  public static parse(value: string): QueryRange | undefined {
    const match = pattern.exec(value.trim());
    if (!match) {
      return undefined;
    }
    const [min, max] = [match[1], match[2]].map((n) => (n ? Number(n) : undefined));
    // "0 to 90" is "90 or less", but "0 or more" does say something: that the number is known
    const range = new QueryRange(min === 0 && max !== undefined ? undefined : min, max);
    return range.isEmpty || (range.min ?? 0) > (range.max ?? Infinity) ? undefined : range;
  }

  public get isEmpty(): boolean {
    return this.min === undefined && this.max === undefined;
  }

  public get isWhole(): boolean {
    return [this.min, this.max].every((n) => n === undefined || Number.isInteger(n));
  }

  public toString(): string {
    return `${this.min ?? ""}..${this.max ?? ""}`;
  }

  /** "84 to 90", "100 or more", "240 or less", with the ends written by `format` */
  public describe(format: (n: number) => string, more: string, less: string): string {
    const { min, max } = this;
    if (min === undefined || max === undefined) {
      return min === undefined ? `${format(max ?? 0)} ${less}` : `${format(min)} ${more}`;
    }
    return min === max ? format(min) : `${format(min)} to ${format(max)}`;
  }
}
