/** Escapes what the text of a search tree uses as syntax */
export const escapeValue = (value: string): string => value.replace(/[\\,;()]/g, "\\$&");

/** "a", "a or b", "a, b or c" */
export const orList = (items: readonly string[]): string =>
  items.length < 3
    ? items.join(" or ")
    : `${items.slice(0, -1).join(", ")} or ${items[items.length - 1]}`;
