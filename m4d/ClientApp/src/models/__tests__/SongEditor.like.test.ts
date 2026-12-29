import { describe, expect, it } from "vitest";
import { ref } from "vue";
import { setupTestEnvironment } from "@/helpers/TestHelpers";
import { DanceQueryItem } from "../DanceQueryItem";
import { DanceRatingVote, VoteDirection } from "../DanceRatingDelta";
import { SongEditor } from "../SongEditor";
import { SongFilter } from "../SongFilter";
import { SongHistory } from "../SongHistory";

setupTestEnvironment();

const base =
  ".Create=\tUser=batch\tTime=01/01/2020 12:00:00\tTitle=Test\t" +
  "Tag+=Cha Cha:Dance|East Coast Swing:Dance\tDanceRating=CHA+5\tDanceRating=ECS+5";

const myVote = (edit: string) => `${base}\t.Edit=\tUser=me\tTime=01/02/2020 12:00:00\t${edit}`;

// Song pages hold the editor in a ref, so test through the same reactive proxy
const makeEditor = (history = base) =>
  ref(new SongEditor(undefined, "me", SongHistory.fromString(history, "song-1")))
    .value as SongEditor;

const makeFilter = (...dances: DanceQueryItem[]) => {
  const filter = new SongFilter();
  filter.dances = dances.map((d) => d.toString()).join(",");
  return filter;
};
const cha = new DanceQueryItem({ id: "CHA", threshold: 1 });
const ecs = new DanceQueryItem({ id: "ECS", threshold: 1 });

const weight = (editor: SongEditor, id = "CHA") => editor.song.findDanceRatingById(id)?.weight;
const edits = (editor: SongEditor) => editor.editHistory.properties.map((p) => p.toString());

describe("SongEditor like votes", () => {
  it("votes up for a favorite and down for a block", () => {
    const liked = makeEditor();
    liked.setLike(true, makeFilter(cha));
    expect(liked.likeState).toBe(true);
    expect(liked.song.danceVote("CHA")).toBe(true);
    expect(weight(liked)).toBe(6);
    expect(weight(liked, "ECS")).toBe(5);

    const blocked = makeEditor();
    blocked.setLike(false, makeFilter(cha));
    expect(blocked.likeState).toBe(false);
    expect(blocked.song.danceVote("CHA")).toBe(false);
    expect(weight(blocked)).toBe(4);
  });

  it("only votes when the filter is for a single dance", () => {
    [undefined, new SongFilter(), makeFilter(cha, ecs)].forEach((filter) => {
      const editor = makeEditor();
      editor.setLike(true, filter);
      expect(editor.likeState).toBe(true);
      expect(edits(editor).some((p) => p.startsWith("DanceRating"))).toBe(false);
    });
  });

  it("replaces and then takes back the vote as the like button rotates", () => {
    const editor = makeEditor();
    const filter = makeFilter(cha);

    editor.toggleLike(filter);
    expect([editor.likeState, editor.song.danceVote("CHA"), weight(editor)]).toEqual([
      true,
      true,
      6,
    ]);
    editor.toggleLike(filter);
    expect([editor.likeState, editor.song.danceVote("CHA"), weight(editor)]).toEqual([
      false,
      false,
      4,
    ]);
    editor.toggleLike(filter);
    expect(editor.likeState ?? undefined).toBeUndefined();
    expect(editor.song.danceVote("CHA")).toBeUndefined();
    expect(weight(editor)).toBe(5);
    expect(edits(editor).some((p) => p.startsWith("DanceRating"))).toBe(false);
  });

  it("doesn't toggle off a matching vote, and flips one that came with the saved like", () => {
    const up = myVote("Like=true\tTag+=Cha Cha:Dance\tDanceRating=CHA+1");

    const same = makeEditor(up);
    same.setLike(true, makeFilter(cha));
    expect(same.song.danceVote("CHA")).toBe(true);
    expect(weight(same)).toBe(6);

    const opposite = makeEditor(up);
    opposite.setLike(false, makeFilter(cha));
    expect(opposite.song.danceVote("CHA")).toBe(false);
    expect(weight(opposite)).toBe(4);
    opposite.setLike(null, makeFilter(cha));
    expect(opposite.song.danceVote("CHA")).toBe(true);
    expect(weight(opposite)).toBe(6);
  });

  it("leaves a saved vote alone when it didn't agree with the saved like", () => {
    ["", "Like=true\t"].forEach((like) => {
      const editor = makeEditor(myVote(`${like}Tag+=!Cha Cha:Dance\tDanceRating=CHA-1`));
      editor.setLike(true, makeFilter(cha));
      expect(editor.likeState).toBe(true);
      expect(editor.song.danceVote("CHA")).toBe(false);
      expect(weight(editor)).toBe(4);
    });
  });

  it("confirms the like's vote with the chosen family, and then toggles it off", () => {
    const editor = makeEditor();
    const vote = new DanceRatingVote("CHA", VoteDirection.Up, ["American"]);
    editor.setLike(true, makeFilter(cha));

    editor.danceVote(vote);
    expect([editor.song.danceVote("CHA"), weight(editor)]).toEqual([true, 6]);
    expect(edits(editor)).toContain("Tag+:CHA=American:Style");

    editor.danceVote(vote);
    expect([editor.song.danceVote("CHA"), weight(editor)]).toEqual([undefined, 5]);
  });

  it("lets a direct vote reverse the like's vote and keeps it", () => {
    const editor = makeEditor();
    editor.setLike(true, makeFilter(cha));
    editor.danceVote(new DanceRatingVote("CHA", VoteDirection.Down));
    editor.setLike(true, makeFilter(cha));
    expect([editor.song.danceVote("CHA"), weight(editor)]).toEqual([false, 4]);
  });

  it("votes from the like after a direct vote was cancelled", () => {
    const editor = makeEditor();
    editor.danceVote(new DanceRatingVote("CHA", VoteDirection.Down));
    editor.danceVote(new DanceRatingVote("CHA", VoteDirection.Down));
    editor.setLike(true, makeFilter(cha));
    expect([editor.song.danceVote("CHA"), weight(editor)]).toEqual([true, 6]);
  });

  it("leaves a vote made directly in the same edit alone", () => {
    const editor = makeEditor();
    editor.danceVote(new DanceRatingVote("CHA", VoteDirection.Down));
    editor.setLike(true, makeFilter(cha));
    expect(editor.likeState).toBe(true);
    expect(editor.song.danceVote("CHA")).toBe(false);
  });

  it("keeps a saved vote when the like is later removed", () => {
    const editor = makeEditor();
    editor.setLike(true, makeFilter(cha));
    editor.commit();
    editor.setLike(null, makeFilter(cha));
    expect(editor.song.danceVote("CHA")).toBe(true);
  });

  it("tags the family from the filter, and none when it is ambiguous", () => {
    const tagged = makeEditor();
    tagged.setLike(
      true,
      makeFilter(new DanceQueryItem({ id: "CHA", threshold: 1, tags: "+International:Style" })),
    );
    expect(edits(tagged)).toContain("Tag+:CHA=International:Style");

    const untagged = makeEditor();
    untagged.setLike(true, makeFilter(cha));
    expect(edits(untagged).some((p) => p.startsWith("Tag+:CHA"))).toBe(false);
  });

  it("doesn't vote on a dance the song isn't rated for", () => {
    const editor = makeEditor();
    editor.setLike(true, makeFilter(new DanceQueryItem({ id: "SWZ", threshold: 1 })));
    expect(editor.song.danceVote("SWZ")).toBeUndefined();
    expect(edits(editor).some((p) => p.startsWith("DanceRating"))).toBe(false);
  });
});
