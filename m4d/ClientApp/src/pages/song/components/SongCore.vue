<script setup lang="ts">
import { DanceRatingVote, VoteDirection } from "@/models/DanceRatingDelta";
import { AlbumDetails } from "@/models/AlbumDetails";
import { DanceRating } from "@/models/DanceRating";
import { Song } from "@/models/Song";
import { SongDetailsModel } from "@/models/SongDetailsModel";
import { SongEditor } from "@/models/SongEditor";
import { PropertyType, SongProperty } from "@/models/SongProperty";
import { Tag, TagContext } from "@/models/Tag";
import { TrackModel } from "@/models/TrackModel";
import { getMenuContext } from "@/helpers/GetMenuContext";
import { SITE_ADMIN_ROLE } from "@/models/MenuContext";
import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { computed, nextTick, onBeforeMount, onBeforeUnmount, ref, watch } from "vue";
import type { SongHistory } from "@/models/SongHistory";
import { useToast, useModal } from "bootstrap-vue-next";
import { TagHandler } from "@/models/TagHandler";
import { useFocus } from "@vueuse/core";

const context = getMenuContext();
const danceDB = safeDanceDatabase();
const { create: createToast } = useToast();
const { create, hide } = useModal();

const props = defineProps<{
  model: SongDetailsModel;
  startEditing?: boolean;
  creating?: boolean;
}>();

const emit = defineEmits<{
  "cancel-changes": [];
  "song-saved": [];
}>();

const undoForm = ref<HTMLFormElement | null>(null);

const songStore = ref(
  props.model.songHistory
    ? Song.fromHistory(props.model.songHistory, props.model.userName)
    : new Song(),
);
const editor = ref<SongEditor | null>(
  props.model.userName && props.model.songHistory
    ? new SongEditor(context.axiosXsrf, props.model.userName, props.model.songHistory)
    : null,
);
let toastValue: string | undefined;

const edit = ref(props.startEditing);
const pendingEditTargetSelector = ref<string | undefined>(undefined);
const focusTarget = ref<HTMLElement | null>(null);
const { focused } = useFocus(focusTarget);

const tagModalVisible = ref(false);
const currentTag = ref<TagHandler>(new TagHandler({ tag: Tag.fromString("Placeholder:Other") }));

const adminProperties = computed<string>({
  get: () => {
    if (!context.isAdmin) {
      throw new Error("Unauthorized");
    }

    const properties = editor.value
      ? editor.value.history.properties
      : props.model.songHistory.properties;

    return computePropertyString(properties as SongProperty[]);
  },
  set: (properties: string) => {
    safeEditor.value.adminEdit(properties.replaceAll("\n", "\t").replaceAll("\t\t", "\t"));
  },
});
const song = computed(() => (editor.value ? editor.value.song : songStore.value));
const safeEditor = computed(() => {
  if (!editor.value) {
    throw new Error("Can't edit if not logged in");
  }
  return editor.value;
});
const filter = computed(() => props.model.filter);
const canSkipDanceRequirement = computed(() => context.isAdmin || context.canEdit);
const showSave = computed(() => {
  const isAdminEditing = context.isAdmin && edit.value;
  if (isAdminEditing) {
    return true;
  }
  if (!modified.value) {
    return false;
  }
  // New songs require at least one dance vote before they can be saved, unless
  // the user has a privileged role. Existing songs don't have this requirement.
  if (props.creating) {
    return checkDances.value || canSkipDanceRequirement.value;
  }
  return checkDances.value || edit.value;
});
const history = computed(() => (editor.value ? editor.value.history : props.model.songHistory));
// Admins merging songs pick the key fields from any value the songs held.
const alternatives = computed<Partial<Record<string, string[]>>>(() =>
  context.isAdmin
    ? Object.fromEntries(
        [
          PropertyType.titleField,
          PropertyType.artistField,
          PropertyType.tempoField,
          PropertyType.lengthField,
        ].map((name) => [name, props.model.songHistory.fieldValues(name)]),
      )
    : {},
);
const modified = computed(() => {
  const value = editor.value?.modified ?? false;
  if (value && !toastValue) {
    toastValue = "save-toast";
    createToast({
      title: "Don't Forget!",
      variant: "primary",
      pos: "top-center",

      body: `Click '${saveText.value}' to save your changes`,
      id: toastValue,
    });
  }
  return value;
});

// Who gets the Edit button at all. canEdit belongs here alongside canTag: without it an account
// can be permitted to change a field (the Artist credit, the individual artist list) and still
// have no way to reach the editor.
const canOpenEditor = computed(() => context.canTag || context.canEdit);

const canEditArtists = computed(
  () => !!context.artistIndex && (context.isAdmin || context.canEdit || isCreator.value),
);
const updateArtists = (artists?: string[]): void => {
  safeEditor.value.setArtists(artists);
};

const explicitDanceIds = computed(() => {
  return song.value.explicitDanceIds;
});

const explicitDanceRatings = computed(() => {
  const ratings = song.value.danceRatings ?? [];
  return explicitDanceIds.value.map((id) => ratings.find((dr) => dr.danceId === id)!);
});

const hasUserChanges = computed(() => !!editor.value?.userHasPreviousChanges);
const editing = computed(() => modified.value || edit.value);
const isCreator = computed(() => {
  const userName = props.model.userName;
  return !!userName && song.value.isCreator(userName);
});
const checkDances = computed(
  () => (song.value.hasDances || editor.value?.initialSong.hasDances) ?? false,
);
const deleteLink = computed(() => `/song/delete?id=${props.model.songHistory.id}`);
const updateServices = computed(
  () => `/song/UpdateSongAndServices?id=${song.value.songId}&filter=${filter.value.encodedQuery}`,
);
const commentPlaceholder = computed(() => {
  return (
    `Add comments about this song and its general dancability.  If you have any comments about ` +
    `how this song relates to a particular dance style please vote on that dance style in the ` +
    `"Dances" section and add your comments there.`
  );
});
const saveText = computed(() => (props.creating ? "Add Song" : "Save Changes"));

const computePropertyString = (properties: SongProperty[]): string => {
  return properties.map((p) => p.toString()).join("\n");
};
const onDanceVote = (vote: DanceRatingVote): void => {
  safeEditor.value.danceVote(vote);
  edit.value = true;
};
const onDeleteAlbum = (album: AlbumDetails): void => {
  safeEditor.value.addAlbumProperty(PropertyType.albumField, undefined, album.index!);
};
const onDeleteDance = (dr: DanceRating): void => {
  const tag = Tag.fromParts(danceDB.fromId(dr.danceId)!.name, "Dance");
  safeEditor.value.addProperty(PropertyType.deleteTag, tag.key);
};
const addProperty = (property: SongProperty): void => {
  safeEditor.value.addProperty(property.name, property.value);
};
const onClickLike = (): void => {
  safeEditor.value.toggleLike(filter.value);
};

const addDance = (danceId?: string, persist?: boolean, familyTag?: string): void => {
  if (!danceId) {
    return;
  }

  const styles = danceDB.getStyleFamilies(danceId);

  // If familyTag provided from instance click, use it directly
  if (familyTag) {
    safeEditor.value.danceVote(new DanceRatingVote(danceId, VoteDirection.Up, [familyTag]));
    if (!persist) {
      hide();
    }
    edit.value = true;
    return;
  }

  // If dance has only one family, auto-select and vote with that family
  if (styles.length === 1) {
    const family = styles[0];
    if (family) {
      safeEditor.value.danceVote(new DanceRatingVote(danceId, VoteDirection.Up, [family]));
    }
    if (!persist) {
      hide();
    }
    edit.value = true;
    return;
  }

  // For multi-family dances clicked on main row: vote without family tag
  // (User can expand and click specific instance if they want a family tag)
  safeEditor.value.danceVote(new DanceRatingVote(danceId, VoteDirection.Up));
  if (!persist) {
    hide();
  }
  edit.value = true;
};
const updateField = (property: SongProperty): void => {
  safeEditor.value.modifyProperty(property.name, property.value);
};
const onReplaceHistory = (properties: SongProperty[]): void => {
  safeEditor.value.replaceAll(properties);
  edit.value = true;
};
const undoUserChanges = async (): Promise<void> => {
  try {
    if (
      await create({
        title: "Please Confirm",
        body: "Are you sure you want to undo all of your edits to this song?",
        size: "sm",
        buttonSize: "sm",
        okVariant: "danger",
        okTitle: "YES",
        cancelTitle: "NO",
      }).show()
    ) {
      undoForm.value?.submit();
    }
  } catch (err) {
    console.error(err);
  }
};
const adminUndoUserChanges = (event: Event) => {
  if (event.defaultPrevented) {
    (event.target as HTMLFormElement).submit();
  }
};

const updateSong = (): void => {
  songStore.value = editor.value!.song;
};
const setEdit = (): void => {
  pendingEditTargetSelector.value = undefined;
  edit.value = true;
};
const requestEdit = (targetSelector?: string): void => {
  pendingEditTargetSelector.value = targetSelector;
  edit.value = true;
};

const nextFrame = async (): Promise<void> => {
  await new Promise<void>((resolve) => {
    requestAnimationFrame(() => resolve());
  });
};

const supportsSelect = (target: HTMLElement): target is HTMLInputElement | HTMLTextAreaElement => {
  if (target instanceof HTMLTextAreaElement) {
    return true;
  }

  if (!(target instanceof HTMLInputElement)) {
    return false;
  }

  const selectableTypes = new Set(["", "text", "search", "url", "tel", "password", "email"]);
  return selectableTypes.has(target.type);
};

const findFocusTarget = (targetSelector: string): HTMLElement | null => {
  try {
    return document.querySelector(targetSelector) as HTMLElement | null;
  } catch {
    return null;
  }
};

const focusEditTarget = async (): Promise<void> => {
  await nextTick();
  await nextFrame();
  await nextTick();

  const targetSelector = pendingEditTargetSelector.value;
  if (!targetSelector) {
    return;
  }

  const target = findFocusTarget(targetSelector);

  if (!target) {
    return;
  }

  focusTarget.value = target;
  if (typeof target.scrollIntoView === "function") {
    target.scrollIntoView({ block: "center", inline: "nearest" });
  }
  focused.value = true;

  if (supportsSelect(target)) {
    target.select();
  }
};

watch(edit, async (isEditing, wasEditing) => {
  if (isEditing && !wasEditing) {
    await focusEditTarget();
  }
});
const addTrack = (track: TrackModel): void => {
  editor.value?.addAlbumFromTrack(track);
};
const onInsertSongProperty = (index: number, prop: string): void => {
  safeEditor.value.insertProperty(index, prop);
};
const leaveWarning = (event: BeforeUnloadEvent): void => {
  if (modified.value) {
    event.preventDefault();
    // This is included for earlier versions of Chrome
    event.returnValue = "You have unsaved changes.  Are you sure you want to leave?";
  }
};
const cancelChanges = (): void => {
  editor.value!.revert();
  edit.value = false;
  toastValue = undefined;
  emit("cancel-changes");
};
const saveChanges = async (): Promise<void> => {
  if (props.creating) {
    await editor.value!.create();
  } else {
    await editor.value!.saveChanges();
  }

  edit.value = false;

  if (props.startEditing) {
    emit("song-saved");
  }
};

const showTagModal = (handler: TagHandler): void => {
  currentTag.value = handler;
  tagModalVisible.value = true;
};

onBeforeMount(() => {
  window.addEventListener("beforeunload", leaveWarning);
});
onBeforeUnmount(() => {
  window.removeEventListener("beforeunload", leaveWarning);
});
</script>

<template>
  <div>
    <BRow>
      <BCol>
        <h1>
          <SongLikeButton
            :user="model.userName"
            :song="song as Song"
            :scale="1"
            :toggle-behavior="true"
            @click-like="onClickLike"
          />
          <i
            ><FieldEditor
              name="Title"
              :value="song.title"
              :editing="editing"
              :alternatives="alternatives[PropertyType.titleField]"
              :is-creator="isCreator"
              :role="SITE_ADMIN_ROLE"
              @update-field="updateField($event)"
          /></i>
          <span v-if="song.artist" style="font-size: 0.75em; padding-left: 0.5em"> by </span>
          <FieldEditor
            name="Artist"
            :value="song.artist"
            :editing="editing"
            :alternatives="alternatives[PropertyType.artistField]"
            :is-creator="isCreator"
            :roles="[SITE_ADMIN_ROLE, 'canEdit']"
            @update-field="updateField($event)"
          >
            <span v-if="song.artist" style="font-size: 0.75em"
              ><ArtistCredit :song="song as Song" :individual="context.artistIndex"
            /></span>
          </FieldEditor>
        </h1>
        <ArtistsEditor
          v-if="editing && canEditArtists && song.artist"
          :song="song as Song"
          class="mb-2"
          @update-artists="updateArtists"
        />
      </BCol>
      <BCol v-if="editing || canOpenEditor" cols="auto">
        <span v-if="context.isAdmin">
          <BButton
            v-if="!context.isProduction"
            :href="`https://music4dance.net/song/details?id=${song.songId}`"
            class="me-1"
            target="_blank"
            >Production</BButton
          >
          <BButton
            v-if="!context.isTest"
            :href="`https://m4d-linux.azurewebsites.net/song/details?id=${song.songId}`"
            class="me-1"
            target="_blank"
            >Test</BButton
          >
          <BButton
            v-if="!context.isLocal"
            :href="`https://localhost:5001/song/details?id=${song.songId}`"
            class="me-1"
            target="_blank"
            >Local</BButton
          >
        </span>
        <BButton
          v-if="!editing && context.isAdmin"
          variant="outline-danger"
          class="me-1"
          :href="deleteLink"
          >Delete</BButton
        >
        <BButton v-if="editing" variant="outline-primary" class="me-1" @click="cancelChanges"
          >Cancel</BButton
        >
        <BButton v-else variant="outline-primary" class="me-1" @click="setEdit">Edit</BButton>
        <BButton v-show="showSave" variant="primary" @click="saveChanges">{{ saveText }}</BButton>
      </BCol>
    </BRow>
    <BRow class="mb-2">
      <BCol md="4"
        ><PurchaseSection
          :purchase-infos="song.getPurchaseInfos()"
          :filter="model.filter"
          :song-id="song.songId"
        />
      </BCol>
      <BCol md="4">
        <div data-edit-target="song-tags">
          <TagListEditor
            :container="song"
            :filter="filter"
            :user="model.userName"
            :editor="editor as SongEditor"
            :edit="edit"
            :context="TagContext.Song"
            :system-tag-keys="(history as SongHistory)?.systemTagKeys"
            @edit="requestEdit($event)"
            @update-song="updateSong"
            @tag-clicked="showTagModal"
          />
        </div>
      </BCol>
      <BCol v-if="song.hasSample" md="4">
        <audio controls class="mx-auto">
          <source :src="song.sample" type="audio/mpeg" />
          Your browser does not support audio.
        </audio>
        <CommentEditor
          :container="song"
          :editor="editor as SongEditor"
          :edit="edit"
          :rows="6"
          :placeholder="commentPlaceholder"
        />
      </BCol>
    </BRow>
    <BRow class="mb-2">
      <BCol md="4">
        <DanceDetails
          title="Dances"
          class="mb-2"
          :song="song as Song"
          :dance-ratings="explicitDanceRatings as DanceRating[]"
          :user="model.userName"
          :filter="model.filter"
          :editor="editor as SongEditor"
          :edit="edit"
          :history="history as SongHistory"
          @dance-vote="onDanceVote($event)"
          @update-song="updateSong"
          @edit="requestEdit"
          @delete-dance="onDeleteDance($event)"
          @tag-clicked="showTagModal"
        />
        <BButton v-if="!!model.userName" v-b-modal.dance-chooser variant="primary" class="mt-2"
          >Add Dance Style</BButton
        >
      </BCol>
      <BCol md="auto"
        ><SongStats
          :song="song as Song"
          :editing="editing"
          :is-creator="isCreator"
          :user="model.userName"
          :alternatives="alternatives"
          @update-field="updateField($event)"
          @edit="requestEdit($event)"
        /><BButton
          v-if="hasUserChanges && !editing"
          variant="outline-primary"
          @click="undoUserChanges"
          >Undo My Changes</BButton
        >
        <form
          v-show="false"
          id="undoForm"
          ref="undoForm"
          action="/song/undoUserChanges"
          method="post"
        >
          <input type="hidden" name="__RequestVerificationToken" :value="context.xsrfToken" />
          <input type="hidden" name="id" :value="song.songId" />
          <input type="hidden" name="filter" :value="model.filter.query" />
        </form>
      </BCol>
    </BRow>
    <BRow v-if="editor && context.canEdit">
      <BCol>
        <WaltzCorrectionCard
          :song="song as Song"
          :editor="editor as SongEditor"
          :editing="editing"
          :user="model.userName"
          :can-edit="context.canEdit"
          @edit="setEdit"
        />
      </BCol>
    </BRow>
    <BRow>
      <BCol v-if="song.albums"
        ><AlbumList
          :albums="song.albums as AlbumDetails[]"
          :editing="edit"
          @delete-album="onDeleteAlbum($event)"
        />
        <div v-if="context.isAdmin" class="mt-2">
          <TrackList
            v-if="editing && context.isAdmin"
            :song="song as Song"
            :editing="edit"
            @add-track="addTrack"
            @add-property="addProperty($event)"
          />
          <h3>Admin Edit</h3>
          <BFormTextarea id="admin-edit" v-model="adminProperties" :readonly="!edit" rows="10" />
          <h3>Undo User Edits</h3>
          <BForm
            v-for="mb in song.modifiedBy"
            :id="`${mb.userName}-undo`"
            :key="mb.userName"
            action="/song/undoUserChanges"
            method="post"
            class="m-1"
            style="display: inline-block"
            novalidate
            @submit="adminUndoUserChanges"
          >
            <input type="hidden" name="__RequestVerificationToken" :value="context.xsrfToken" />
            <input type="hidden" name="id" :value="song.songId" />
            <input type="hidden" name="userName" :value="mb.userName" />
            <BButton type="submit">{{ mb.userName }}</BButton>
          </BForm>
          <UnmergeSection
            v-if="model.songHistory"
            :history="model.songHistory as SongHistory"
            :disabled="editing"
          />
          <div class="mb-2">
            <h3>Admin Actions</h3>
            <BButton variant="outline-primary" :href="updateServices">Update Services</BButton>
          </div>
          <SongHistoryLog
            v-if="model.songHistory"
            :history="history as SongHistory"
            :editing="editing"
            @delete-property="safeEditor.deleteProperty($event)"
            @promote-property="safeEditor.promoteProperty($event)"
            @move-property-up="safeEditor.movePropertyUp($event)"
            @move-property-down="safeEditor.movePropertyDown($event)"
            @move-property-first="safeEditor.movePropertyFirst($event)"
            @move-property-last="safeEditor.movePropertyLast($event)"
            @insert-property="onInsertSongProperty"
            @replace-history="onReplaceHistory($event)"
          />
        </div>
      </BCol>
      <BCol v-if="model.songHistory">
        <SongHistoryViewer :history="history as SongHistory" :authenticated="!!model.userName" />
      </BCol>
    </BRow>
    <DanceChooser
      :filter-ids="explicitDanceIds"
      :tempo="song.tempo"
      :numerator="song.numerator"
      :hide-name-link="true"
      @choose-dance="addDance"
    />
    <TagModal v-model="tagModalVisible" :tag-handler="currentTag as TagHandler" />
  </div>
</template>
