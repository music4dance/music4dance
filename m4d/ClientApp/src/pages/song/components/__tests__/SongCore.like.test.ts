import { describe, expect, it, vi } from "vitest";
import { shallowMount } from "@vue/test-utils";
import SongCore from "../SongCore.vue";
import SongLikeButton from "@/components/SongLikeButton.vue";
import { setupTestEnvironment } from "@/helpers/TestHelpers";
import { MenuContext } from "@/models/MenuContext";
import { Song } from "@/models/Song";
import { SongDetailsModel } from "@/models/SongDetailsModel";
import { SongFilter } from "@/models/SongFilter";
import { SongHistory } from "@/models/SongHistory";

setupTestEnvironment();

vi.mock("@/helpers/GetMenuContext", () => ({
  getMenuContext: () => new MenuContext({ userName: "me" }),
}));
vi.mock("bootstrap-vue-next", () => ({
  useToast: () => ({ create: vi.fn() }),
  useModal: () => ({ create: vi.fn(), hide: vi.fn() }),
}));

const likeWithFilter = async (dances?: string): Promise<Song> => {
  const filter = new SongFilter();
  filter.dances = dances;
  const wrapper = shallowMount(SongCore, {
    props: {
      model: new SongDetailsModel({
        userName: "me",
        filter,
        songHistory: SongHistory.fromString(
          ".Create=\tUser=batch\tTime=01/01/2020 12:00:00\tTitle=Test\t" +
            "Tag+=Cha Cha:Dance\tDanceRating=CHA+3",
          "song-1",
        ),
      }),
    },
    global: {
      components: { SongLikeButton },
      renderStubDefaultSlot: true,
      stubs: {
        BRow: { template: "<div><slot /></div>" },
        BCol: { template: "<div><slot /></div>" },
      },
    },
  });
  const button = wrapper.findComponent({ name: "SongLikeButton" });
  button.vm.$emit("click-like", "song-1");
  await wrapper.vm.$nextTick();
  const song = button.props("song") as Song;
  wrapper.unmount();
  return song;
};

describe("SongCore like votes", () => {
  it("votes on the dance when the search was for a single dance", async () => {
    const song = await likeWithFilter("CHA");
    expect(song.getUserModified("me")?.like).toBe(true);
    expect(song.danceVote("CHA")).toBe(true);
  });

  it("only likes the song otherwise", async () => {
    const song = await likeWithFilter();
    expect(song.getUserModified("me")?.like).toBe(true);
    expect(song.danceVote("CHA")).toBeUndefined();
  });
});
