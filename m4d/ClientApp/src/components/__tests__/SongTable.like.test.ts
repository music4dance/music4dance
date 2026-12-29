import { describe, expect, it, vi } from "vitest";
import { shallowMount } from "@vue/test-utils";
import { setupTestEnvironment } from "@/helpers/TestHelpers";
import { MenuContext } from "@/models/MenuContext";
import { SongEditor } from "@/models/SongEditor";
import { SongFilter } from "@/models/SongFilter";
import { SongHistory } from "@/models/SongHistory";
import LikeModal from "../LikeModal.vue";
import SongTable from "../SongTable.vue";

setupTestEnvironment();

vi.mock("@/helpers/GetMenuContext", () => ({
  getMenuContext: () => new MenuContext({ userName: "me", userId: "id-me" }),
}));
vi.mock("bootstrap-vue-next", async (original) => ({
  ...(await original<typeof import("bootstrap-vue-next")>()),
  useModal: () => ({ hide: vi.fn() }),
}));

const makeHistory = (weight: number) =>
  SongHistory.fromString(
    ".Create=\tUser=batch\tTime=01/01/2020 12:00:00\tTitle=Test\t" +
      `Tag+=Cha Cha:Dance\tDanceRating=CHA+${weight}`,
    "song-1",
  );

const saveLike = async (weight: number, like: boolean) => {
  const filter = new SongFilter();
  filter.dances = "CHA";
  const wrapper = shallowMount(SongTable, {
    props: { histories: [makeHistory(weight)], filter },
    global: {
      components: { LikeModal },
      stubs: { BTable: { name: "BTable", props: ["items"], template: "<div />" } },
    },
  });
  const modal = wrapper.findComponent({ name: "LikeModal" });
  expect(modal.props("filter").dances).toBe("CHA");

  const editor = new SongEditor(undefined, "me", makeHistory(weight));
  editor.setLike(like, modal.props("filter"));
  modal.vm.$emit("edit-song", editor.editHistory);
  await wrapper.vm.$nextTick();
  return wrapper.findComponent({ name: "BTable" }).props("items") as SongEditor[];
};

describe("SongTable like votes", () => {
  it("keeps a liked song and shows the vote", async () => {
    const items = await saveLike(1, true);
    expect(items).toHaveLength(1);
    expect(items[0]!.song.danceVote("CHA")).toBe(true);
  });

  it("keeps a blocked song that still has votes for the dance", async () => {
    const items = await saveLike(3, false);
    expect(items).toHaveLength(1);
    expect(items[0]!.likeState).toBe(false);
  });

  it("drops a blocked song that has no votes left for the dance", async () => {
    expect(await saveLike(1, false)).toHaveLength(0);
  });
});
