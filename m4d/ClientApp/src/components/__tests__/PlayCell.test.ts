import { describe, expect, it, vi } from "vitest";
import { shallowMount } from "@vue/test-utils";
import { setupTestEnvironment } from "@/helpers/TestHelpers";
import { MenuContext } from "@/models/MenuContext";
import { SongEditor } from "@/models/SongEditor";
import { SongFilter } from "@/models/SongFilter";
import { SongHistory } from "@/models/SongHistory";
import DanceVote from "../DanceVote.vue";
import PlayCell from "../PlayCell.vue";
import SongLikeButton from "../SongLikeButton.vue";

setupTestEnvironment();

vi.mock("@/helpers/GetMenuContext", () => ({
  getMenuContext: () => new MenuContext({}),
}));

const mountCell = (danceId: string) => {
  const filter = new SongFilter();
  filter.dances = danceId;
  const history = SongHistory.fromString(
    ".Create=\tUser=batch\tTime=01/01/2020 12:00:00\tTitle=Test\t" +
      "Tag+=Cha Cha:Dance\tDanceRating=CHA+1",
    "song-1",
  );
  return shallowMount(PlayCell, {
    props: { editor: new SongEditor(undefined, undefined, history), filter },
    global: { components: { DanceVote, SongLikeButton } },
  });
};

describe("PlayCell", () => {
  it("shows the vote for the dance the list is filtered to", () => {
    expect(mountCell("CHA").findComponent({ name: "DanceVote" }).exists()).toBe(true);
  });

  // The server's rating and the client's can disagree when the user lookup is down and every voter
  // arrives as *UNAVAILABLE*. The cell used to throw then, losing the like and play buttons too.
  it("leaves out only the vote when the song has no rating for the dance", () => {
    const cell = mountCell("SWZ");
    expect(cell.findComponent({ name: "DanceVote" }).exists()).toBe(false);
    expect(cell.findComponent({ name: "SongLikeButton" }).exists()).toBe(true);
  });
});
