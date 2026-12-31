import { describe, expect, test } from "vitest";
import { Tag } from "../Tag";
import { TagDatabase } from "../TagDatabase";

describe("TagDatabase", () => {
  test("lists a tag once when the server's list has caught up with the session's", () => {
    const database = new TagDatabase(
      [Tag.fromKey("Flop:Other", 1)],
      [Tag.fromKey("flop:Other", 1), Tag.fromKey("Fresh:Other", 1)],
    );

    expect(database.tags.map((t) => t.key)).toEqual(["Flop:Other", "Fresh:Other"]);
  });
});
