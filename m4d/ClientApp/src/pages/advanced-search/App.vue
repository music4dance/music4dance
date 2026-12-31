<script setup lang="ts">
import { DanceGroup } from "@/models/DanceDatabase/DanceGroup";
import { DanceQuery } from "@/models/DanceQuery";
import { SongFilter } from "@/models/SongFilter";
import { SongSort, SortOrder } from "@/models/SongSort";
import { Tag, TagContext } from "@/models/Tag";
import { UserFilter } from "@/models/UserFilter";
import { UserQuery } from "@/models/UserQuery";
import { getMenuContext } from "@/helpers/GetMenuContext";
import { safeDanceDatabase } from "@/helpers/DanceEnvironmentManager";
import { safeTagDatabase } from "@/helpers/TagEnvironmentManager";
import { useUrlQuerySync } from "@/composables/useUrlQuerySync";
import { computed, ref, shallowRef, watch } from "vue";
import type { DanceDatabase } from "@/models/DanceDatabase/DanceDatabase";
import { DanceQueryItem } from "@/models/DanceQueryItem";
import TagQuerySelector from "./components/TagQuerySelector.vue";
import {
  activityActions,
  buildUserCell,
  listsExpressible,
  listsFromFilter,
  loadUserCell,
  newRow,
  rowProblem,
  type ActivityRow,
  type UserLists,
} from "./userCell";

const context = getMenuContext();
const danceDB: DanceDatabase = safeDanceDatabase();

const allDances = danceDB.all;

const tagDatabase = safeTagDatabase();
const filter = getQueryFilter();
const danceQueryInit = new DanceQuery(filter.dances);

const showDiagnostics = getShowDiagnostics();
const keyWords = ref(filter.searchString ?? "");
const advancedText = ref(false);
const danceQueryItems = ref(danceQueryInit.danceQueryItems);
const danceConnector = ref(danceQueryInit.isExclusive ? "all" : "any");
const dances = computed<string[]>({
  get: () => danceQueryItems.value.map((d) => d.id),
  set: (value: string[]): void => {
    // Sync danceQueryItems with selected dances, preserving thresholds and tags
    danceQueryItems.value = value.map((id) => {
      const existing = danceQueryItems.value.find((d) => d.id === id);
      return existing ? existing : new DanceQueryItem({ id: id, threshold: 1 });
    });
  },
});
const hasDanceDetails = computed(() => {
  return danceQueryItems.value.some((d) => d.threshold > 1 || d.tagQuery?.hasTags);
});
const showDanceDetails = ref(hasDanceDetails.value);
const tags: Tag[] = tagDatabase.tags;

// Which selected dance's rating/tempo fields to use instead of the song's overall ones,
// when more than one dance is selected. Groups have no per-dance rating/tempo fields of
// their own, so a selected group is expanded into its member dances here rather than
// offered directly - e.g. selecting just "Latin" still surfaces Cha Cha, Rumba, etc. so the
// user can scope to one of them. Uses null (not undefined) for "no scope dance chosen" so
// the <select> below matches the same pattern as sortId/sortOptions - BFormSelect doesn't
// reliably show a default-selected option bound to undefined.
const scopeDanceId = ref<string | null>(danceQueryInit.primaryDanceId ?? null);
const scopeDanceOptions = computed(() => {
  const seen = new Set<string>();
  const options: { text: string; value: string }[] = [];
  for (const id of dances.value) {
    const obj = danceDB.fromId(id);
    if (!obj) {
      continue;
    }
    const members = DanceGroup.isGroup(obj) ? obj.dances : [obj];
    for (const member of members) {
      if (!seen.has(member.id)) {
        seen.add(member.id);
        options.push({ text: member.name, value: member.id });
      }
    }
  }
  return options;
});
watch(dances, () => {
  // Clear whenever the scoped dance itself is no longer reachable (deselected directly, or
  // its owning group was deselected), or whenever fewer than two scopable dances remain (the
  // selector that lets the user pick "Overall (default)" again is hidden in that case, so a
  // stale marker would be stuck on with no UI path back to the default).
  if (
    scopeDanceId.value &&
    (!scopeDanceOptions.value.some((o) => o.value === scopeDanceId.value) ||
      scopeDanceOptions.value.length <= 1)
  ) {
    scopeDanceId.value = null;
  }
});
const scopeDanceName = computed(() => {
  // A lone selection only counts as the implicit single dance if it's a real dance - a lone
  // selected group (e.g. just "Latin") has no name of its own to fall back to here, so fall
  // through to the explicit scope marker instead (e.g. "Latin" marked for its "Cha Cha" member).
  if (dances.value.length === 1) {
    const onlyDance = danceDB.danceFromId(dances.value[0]);
    if (onlyDance) {
      return onlyDance.name;
    }
  }
  return scopeDanceId.value ? danceDB.danceFromId(scopeDanceId.value)?.name : undefined;
});

// Initialize tagString and excludeDanceTags from filter
let initialTagString = filter.tags ?? "";
const excludeDanceTags = ref(false);

// Parse initial state from tagString: if it starts with "^", exclude dance_ALL tags
if (initialTagString.startsWith("^")) {
  excludeDanceTags.value = true;
  initialTagString = initialTagString.substring(1);
}

const tagString = ref(initialTagString);

// Check if any style tags are currently selected
const hasStyleTags = computed(() => {
  if (!tagString.value) return false;
  const parts = tagString.value.split("|").map((p) => p.trim());
  const styleTags = tags.filter((tag) => tag.category.toLowerCase() === "style");
  const styleKeys = styleTags.map((tag) => tag.key);

  return parts.some((part) => {
    const cleanPart = part.startsWith("+") || part.startsWith("-") ? part.slice(1) : part;
    return styleKeys.includes(cleanPart);
  });
});

const tempoMin = ref(filter.tempoMin ?? 0);
const tempoMax = ref(filter.tempoMax ?? 400);

const lengthMin = ref(filter.lengthMin ?? 0);
const lengthMax = ref(filter.lengthMax ?? 600);

// The user cell: favorites and blocked for one user, then rows of user activity. A signed-in
// user starts with "me" and the site default of hiding their blocked list.
const defaultUser = context.isAuthenticated ? "me" : undefined;
// A cell loaded from a link can hold clauses the form can't edit; those are shown read-only (see
// loadUserCell)
const loadedCell = loadUserCell(filter.userFilter, {
  defaultUser,
  filterDances: danceQueryInit.danceQueryItems.map((d) => d.id),
  canEditRows: context.isAuthenticated,
});
const userLists = ref<UserLists>(loadedCell.lists);
// Favorites and blocked without unmarked, or nothing checked, can't be searched for: the filter
// keeps the last choice that can while a note says why
const lastExpressibleLists = ref<UserLists>({ ...userLists.value });
watch(
  userLists,
  (lists) => {
    if (listsExpressible(lists)) {
      lastExpressibleLists.value = { ...lists };
    }
  },
  { deep: true },
);
const activityRows = ref<ActivityRow[]>(loadedCell.rows);
// Shown read-only, each with a remove button, and written back unchanged
const fixedClauses = shallowRef<UserQuery[]>(loadedCell.fixed);
// The server ignores these (past the limits, or unusable), so they're dropped with a note
const droppedCount = ref(loadedCell.dropped.length);
const activityCount = computed(
  () => activityRows.value.length + fixedClauses.value.filter((c) => !c.isList).length,
);
const canAddActivity = computed(() => activityCount.value < UserFilter.MaxActivityClauses);
// Everyone gets one activity; more takes premium, which the server enforces
const showActivityPremium = computed(
  () => context.isAuthenticated && !context.isPremium && activityCount.value >= 1,
);
const activityOverPremium = computed(() => showActivityPremium.value && activityCount.value > 1);
// A signed-out visitor can run a search on someone else's activity, but not on their own
const fixedNeedsSignIn = computed(
  () => !context.isAuthenticated && fixedClauses.value.some((c) => isMe(c.userName)),
);

const bonuses = ref(computeBonuses());
const validated = ref(false);
const purchaseParts = SongFilter.splitPurchase(filter.purchase);
const services = ref(purchaseParts.include ? purchaseParts.include.split("") : []);
const excludeServices = ref(purchaseParts.exclude ? purchaseParts.exclude.split("") : []);

const songFilter = computed(() => {
  const scopeId = scopeDanceId.value;
  const danceQuery = DanceQuery.fromParts(
    danceQueryItems.value.map((t) => {
      const match = scopeId ? matchScope(t.id, scopeId) : { primary: false };
      return new DanceQueryItem({
        id: t.id,
        threshold: t.threshold,
        tags: t.tags,
        primary: match.primary || undefined,
        primaryTargetId: match.target,
      }).toString();
    }),
    danceConnector.value === "all",
  );
  const filter = new SongFilter();
  let level = 0;
  if (bonuses.value.indexOf("P") !== -1) {
    level = 1;
  }
  if (bonuses.value.indexOf("D") !== -1) {
    level += 2;
  }
  if (bonuses.value.indexOf("U") !== -1) {
    level += 4;
  }

  filter.action = "advanced";
  filter.searchString = keyWords.value;
  filter.dances = danceQuery.query;
  filter.sortOrder = SongSort.fromParts(sortId.value ?? undefined, sortDirection.value).query;
  const lists = listsExpressible(userLists.value)
    ? userLists.value
    : { ...lastExpressibleLists.value, user: userLists.value.user };
  filter.user = buildUserCell(lists, activityRows.value, fixedClauses.value);
  filter.purchase = SongFilter.joinPurchase(services.value, excludeServices.value);
  filter.tempoMin = tempoMin.value === 0 ? undefined : tempoMin.value;
  filter.tempoMax = tempoMax.value >= 400 ? undefined : tempoMax.value;
  filter.lengthMin = lengthMin.value === 0 ? undefined : lengthMin.value;
  filter.lengthMax = lengthMax.value >= 400 ? undefined : lengthMax.value;
  // Add "^" prefix if dance_ALL tags are excluded
  filter.tags = excludeDanceTags.value ? `^${tagString.value}` : tagString.value;
  filter.level = level ? level : undefined;

  return filter;
});

// "Dance Rating" alone is ambiguous once a scope dance is in effect (see scopeDanceName) -
// name it explicitly, whether that's because it's the only dance selected or because it was
// chosen via the "Sort and Filter by:" selector.
const danceRatingLabel = computed(() => {
  return scopeDanceName.value ? `Dance Rating (${scopeDanceName.value})` : "Dance Rating";
});

const sortOptions = computed(() => [
  { text: computedDefault(), value: null },
  { text: danceRatingLabel.value, value: SortOrder.Dances },
  { text: "Closest Match", value: SortOrder.Match },
  { text: "Title", value: SortOrder.Title },
  { text: "Artist", value: SortOrder.Artist },
  { text: "Tempo", value: SortOrder.Tempo },
  { text: "Length", value: SortOrder.Length },
  { text: "Last Modified", value: SortOrder.Modified },
  { text: "Last Edited", value: SortOrder.Edited },
  { text: "When Added", value: SortOrder.Created },
  { text: "Energy", value: SortOrder.Energy },
  { text: "Mood", value: SortOrder.Mood },
  { text: "Strength of Beat", value: SortOrder.Beat },
  { text: "Comments", value: SortOrder.Comments },
]);

const sortInit = new SongSort(filter.sortOrder, filter.TextSearch);
const validSortOrders = Object.values(SortOrder) as SortOrder[];
const initialSortId = validSortOrders.includes(sortInit.id as SortOrder)
  ? (sortInit.id as SortOrder)
  : null;
const sortId = ref<SortOrder | null>(initialSortId);
const sortDirection = ref(sortInit.direction);

const listsUser = computed(() => {
  const user = userLists.value.user.trim().toLowerCase();
  return {
    my: user === "me" ? "my" : user ? `${userDisplay(user)}'s` : "their",
    disabled: !user,
  };
});

const listsProblem = computed(() => {
  const lists = userLists.value;
  if (listsUser.value.disabled || listsExpressible(lists)) {
    return undefined;
  }
  return lists.favorites || lists.blocked
    ? 'Your favorites and blocked list can only be searched together with "in neither list": check it, or uncheck one of them. Until then the search keeps your last choice.'
    : "Check at least one. Until then the search keeps your last choice.";
});

const includeOptions = [
  { text: "Include songs", value: true },
  { text: "Exclude songs", value: false },
];

// The first row is nearly always "songs I voted for" the dances already chosen, so it starts
// with them; later rows start empty
function addActivityRow(): void {
  if (canAddActivity.value) {
    const first = activityRows.value.length === 0;
    activityRows.value = [
      ...activityRows.value,
      newRow(defaultUser ?? "", first ? { dances: [...dances.value] } : undefined),
    ];
  }
}

function removeActivityRow(key: number): void {
  activityRows.value = activityRows.value.filter((r) => r.key !== key);
}

function removeFixedClause(index: number): void {
  fixedClauses.value = fixedClauses.value.filter((_, i) => i !== index);
}

// A read-only clause as a sentence: "Including songs dwgray voted for Salsa"
function fixedClauseText(clause: UserQuery): string {
  const text = clause.description;
  return text.charAt(0).toUpperCase() + text.slice(1);
}

// An anonymized name (a filter shown to someone other than its owner) reads as "Anonymous" and
// can't be edited: the real name is never shown. Choosing "I" (or "My lists") replaces it.
function isAnonymousUser(user: string): boolean {
  return new UserQuery(`+${user}|a`).isAnonymous;
}

function userDisplay(user: string): string {
  return user ? new UserQuery(`+${user}|a`).displayName : user;
}

// A signed-in user picks "me" or another user from a dropdown, so the special name "me" never
// has to be typed; the name box shows only for another user
type Whose = "me" | "other";

const listsWhoseOptions: { value: Whose; text: string }[] = [
  { value: "me", text: "My lists" },
  { value: "other", text: "Another user's lists" },
];

const rowWhoseOptions: { value: Whose; text: string }[] = [
  { value: "me", text: "I" },
  { value: "other", text: "User" },
];

function isMe(user: string): boolean {
  return user.trim().toLowerCase() === "me";
}

function whose(user: string): Whose {
  return isMe(user) ? "me" : "other";
}

// Switching the lists back from "me" restores the name typed before
let otherListsUser = "";

function setListsWhose(value: unknown): void {
  if (value === "me") {
    if (!isMe(userLists.value.user) && !isAnonymousUser(userLists.value.user)) {
      otherListsUser = userLists.value.user;
    }
    userLists.value.user = "me";
  } else if (isMe(userLists.value.user)) {
    userLists.value.user = otherListsUser;
  }
}

function setRowWhose(row: ActivityRow, value: unknown): void {
  if (value === "me") {
    row.user = "me";
  } else if (isMe(row.user)) {
    row.user = "";
  }
}

function isVoteRow(row: ActivityRow): boolean {
  return row.action === "d" || row.action === "x";
}

function isTagRow(row: ActivityRow): boolean {
  return row.action === "t" || row.action === "r";
}

// Whether the given top-level dance-query item is the current scope dance's owner, and (if
// it's a group) the specific member id to record as its primaryTargetId. A plain dance owns
// the scope by matching its own id directly; a group owns it when scopeId is one of its
// expanded members (see scopeDanceOptions).
function matchScope(itemId: string, scopeId: string): { primary: boolean; target?: string } {
  const dance = danceDB.fromId(itemId);
  if (dance && DanceGroup.isGroup(dance)) {
    return dance.dances.some((d) => d.id === scopeId)
      ? { primary: true, target: scopeId }
      : { primary: false };
  }
  return { primary: itemId === scopeId };
}

function getQueryFilter(): SongFilter {
  const params = new URLSearchParams(window.location.search);
  const filterString = params.get("filter");

  return filterString ? SongFilter.buildFilter(filterString) : new SongFilter();
}

function getShowDiagnostics(): boolean {
  const params = new URLSearchParams(window.location.search);
  const showDiagnostics = params.get("showDiagnostics") ?? params.get("showdiagnostics");

  return !!showDiagnostics && showDiagnostics !== "false";
}

const computedDefault = (): string => {
  // Colon rather than "Default (...)" - danceRatingLabel can itself already be parenthesized
  // (e.g. "Dance Rating (Balboa)"), and nesting parens there would read poorly.
  const value = !!keyWords.value ? "Closest Match" : danceRatingLabel.value;
  return `Default: ${value}`;
};

function computeBonuses(): string[] {
  const bonuses = [];
  if (filter.level && filter.level & 1) {
    bonuses.push("P");
  }
  if (filter.level && filter.level & 2) {
    bonuses.push("D");
  }
  if (filter.level && filter.level & 4) {
    bonuses.push("U");
  }
  return bonuses;
}

async function onSubmit(): Promise<void> {
  const form = document.getElementById("advanced-search") as HTMLFormElement;

  if (form.checkValidity() === true) {
    const min = tempoMin.value;
    const max = tempoMax.value;
    if (min > max) {
      tempoMax.value = min;
      tempoMin.value = max;
    }

    if (lengthMin.value > lengthMax.value) {
      const length = lengthMax.value;
      lengthMax.value = lengthMin.value;
      lengthMin.value = length;
    }

    const loc = window.location;
    const query = songFilter.value.encodedQuery;

    const state = window.location.pathname + `?filter=${query}`;
    window.history.replaceState(null, "", state);

    window.location.href = `${loc.origin}/song/filtersearch?filter=${query}`;
  }

  validated.value = true;
}

function onReset(evt: Event): void {
  evt.preventDefault();

  keyWords.value = "";
  advancedText.value = false;
  dances.value = [];
  danceConnector.value = "any";
  tempoMin.value = 0;
  tempoMax.value = 400;
  lengthMin.value = 0;
  lengthMax.value = 600;
  userLists.value = listsFromFilter(new UserFilter(), defaultUser);
  activityRows.value = [];
  fixedClauses.value = [];
  droppedCount.value = 0;
  services.value = [];
  excludeServices.value = [];
  sortId.value = null;
  sortDirection.value = "asc";
  bonuses.value = [];
  tagString.value = "";
  excludeDanceTags.value = false; // Reset dance_ALL tags toggle

  // Reset danceQueryItems to empty
  danceQueryItems.value = [];
  scopeDanceId.value = null;

  validated.value = false;
}

// Keeps the address bar live as a bookmarkable link to the form's current configuration (mirrors
// what onSubmit already does once, at submit time, via history.replaceState). Declared last since
// its watchEffect reads songFilter eagerly and songFilter's body reaches every ref/computed above.
// useUrlQuerySync encodes its values itself (via URLSearchParams) - pass the raw, unencoded
// `.query`, not `.encodedQuery` (already percent-encoded for direct string concatenation, the
// way onSubmit/resultsLink below use it), or values like "~" would end up double-encoded.
useUrlQuerySync(() => ({
  filter: songFilter.value.query,
  showDiagnostics: showDiagnostics ? "true" : undefined,
}));

// The link worth sharing is the *results* page, not this form's own address - CopyLinkButton
// below uses this as its `url` override instead of the current (form) location.
const resultsLink = computed(
  () => `${window.location.origin}/song/filtersearch?filter=${songFilter.value.encodedQuery}`,
);
</script>

<template>
  <PageFrame id="app">
    <h1 class="col-sm-12" style="font-size: 22px; text-align: center">Advanced Song Search</h1>
    <div style="max-width: 600px; margin-left: auto; margin-right: auto">
      <BForm
        id="advanced-search"
        :validated="validated"
        novalidate
        @submit.stop.prevent="onSubmit"
        @reset="onReset"
      >
        <KeywordEditor
          id="search-string-group"
          v-model="keyWords"
          v-model:advanced="advancedText"
        />

        <BFormGroup id="dance-group" label="Dances:">
          <div style="border: 1px solid #ced4da; border-radius: 0.25rem">
            <DanceSelector id="dance-selector" v-model="dances" :dance-list="allDances" />
            <div class="d-flex mb-2">
              <BFormRadioGroup
                id="dance-connector"
                v-model="danceConnector"
                buttons
                button-variant="outline-secondary"
                :disabled="dances.length < 2"
                class="mx-3"
                size="sm"
              >
                <BFormRadio value="any">Any</BFormRadio>
                <BFormRadio value="all">All</BFormRadio>
              </BFormRadioGroup>
              <BFormCheckbox
                id="show-dance-details"
                v-model="showDanceDetails"
                :unchecked-value="false"
                :disabled="!dances.length || hasDanceDetails"
                switch
              >
                Show Dance Details
              </BFormCheckbox>
            </div>
            <BFormGroup
              v-if="scopeDanceOptions.length > 1"
              id="scope-dance-group"
              label="Sort and Filter by:"
              label-for="scope-dance"
              class="mx-3 mb-2"
            >
              <BFormSelect
                id="scope-dance"
                v-model="scopeDanceId"
                :options="[{ text: 'Overall (default)', value: null }, ...scopeDanceOptions]"
                size="sm"
              />
              <small class="text-muted">
                By default, dance rating sort uses the song's cumulative rating across every dance
                it's rated for (not just the dances selected above), and tempo sort/filtering use
                the song's own tempo. Pick a dance to use that dance's own rating and tempo instead.
              </small>
            </BFormGroup>
            <div v-if="showDanceDetails" class="mx-3 mb-2">
              <div
                v-for="item in danceQueryItems"
                :key="item.id"
                class="border rounded p-3 mt-2 bg-light"
              >
                <!-- Dance name header -->
                <h6 class="mb-2 text-primary fw-bold">
                  {{ item.dance.name }}
                </h6>

                <!-- Threshold control -->
                <BFormGroup
                  :label="`Minimum ${item.dance.name} rating:`"
                  :label-for="`sb-${item.id}`"
                  class="mb-2"
                >
                  <BFormSpinbutton
                    :id="`sb-${item.id}`"
                    v-model="item.threshold"
                    inline
                    min="1"
                    max="30"
                    size="sm"
                    class="d-inline-block"
                  />
                  <small class="text-muted ms-2">
                    ({{ item.threshold === 1 ? "Any rating" : `${item.threshold}+ votes` }})
                  </small>
                </BFormGroup>

                <!-- Dance-specific tag selector -->
                <BFormGroup :label="`${item.dance.name}-specific tags:`" class="mb-0">
                  <TagQuerySelector
                    :model-value="item.tagQuery?.tagList.summary ?? ''"
                    :tag-list="tags"
                    :context="TagContext.Dance"
                    @update:model-value="
                      (val) => {
                        if (val && val.length > 0) {
                          item.tags = val;
                        } else {
                          item.tags = undefined;
                        }
                      }
                    "
                  />
                </BFormGroup>
              </div>
            </div>
          </div>
        </BFormGroup>

        <!-- Song-level Tags Section -->
        <BFormGroup label="Song Tags:">
          <div style="border: 1px solid #ced4da; border-radius: 0.25rem" class="p-3">
            <TagQuerySelector
              v-model="tagString"
              :tag-list="tags"
              :context="excludeDanceTags ? TagContext.Song : [TagContext.Song, TagContext.Dance]"
            />

            <div class="row mt-3">
              <div class="col-6">
                <BFormCheckbox
                  id="exclude-dance-tags"
                  v-model="excludeDanceTags"
                  :unchecked-value="false"
                  :disabled="hasStyleTags"
                  switch
                >
                  Exclude Dance Tags
                </BFormCheckbox>
              </div>
              <div class="col-6">
                <small class="text-muted">
                  Only use song tags (do not include tags from any dance)
                </small>
              </div>
            </div>
          </div>
        </BFormGroup>

        <BFormGroup
          id="tempo-range-group"
          :label="
            scopeDanceName ? `Tempo range for ${scopeDanceName} (BPM):` : 'Tempo range (BPM):'
          "
          label-for="tempo-range"
        >
          <BFormGroup id="tempo-range">
            <div class="d-flex">
              <BFormInput
                id="tempo-min"
                v-model.number="tempoMin"
                type="number"
                min="0"
                max="400"
                style="width: 6rem"
              />
              <span class="mx-2 pt-2">to</span>
              <BFormInput
                id="tempo-max"
                v-model.number="tempoMax"
                type="number"
                min="0"
                max="400"
                style="width: 6rem"
              />
              <div class="invalid-feedback">Tempos must be between 0 and 400 BPM</div>
            </div>
          </BFormGroup>
        </BFormGroup>

        <BFormGroup
          id="length-range-group"
          label="Length range (seconds):"
          label-for="length-range"
        >
          <BFormGroup id="length-range">
            <div class="d-flex">
              <BFormInput
                id="length-min"
                v-model.number="lengthMin"
                type="number"
                min="0"
                max="600"
                style="width: 6rem"
              />
              <span class="mx-2 pt-2">to</span>
              <BFormInput
                id="length-max"
                v-model.number="lengthMax"
                type="number"
                min="0"
                max="600"
                style="width: 6rem"
              />
              <div class="invalid-feedback">Length must be between 0 and 600 seconds</div>
            </div>
          </BFormGroup>
        </BFormGroup>

        <BFormGroup id="user-group" class="mb-3" label="By User:">
          <BAlert
            v-if="droppedCount"
            id="user-dropped"
            :model-value="true"
            variant="warning"
            class="small py-2"
          >
            {{ droppedCount === 1 ? "One part" : `${droppedCount} parts` }} of this search's user
            filter couldn't be used ({{ droppedCount === 1 ? "it was" : "they were" }} past the
            limit or incomplete) and {{ droppedCount === 1 ? "was" : "were" }} removed.
          </BAlert>
          <div style="border: 1px solid #ced4da; border-radius: 0.25rem" class="p-3">
            <BFormGroup
              id="lists-group"
              class="mb-4"
              label="Include songs that are:"
              :label-for="defaultUser ? 'lists-whose' : 'user'"
            >
              <div class="d-flex flex-wrap gap-2">
                <BFormSelect
                  v-if="defaultUser"
                  id="lists-whose"
                  :model-value="whose(userLists.user)"
                  :options="listsWhoseOptions"
                  style="width: auto"
                  @update:model-value="setListsWhose"
                />
                <BFormInput
                  v-if="!defaultUser || !isMe(userLists.user)"
                  id="user"
                  :model-value="userDisplay(userLists.user)"
                  :disabled="isAnonymousUser(userLists.user)"
                  placeholder="User name"
                  aria-label="User name"
                  style="width: 12rem"
                  @update:model-value="(v) => (userLists.user = String(v ?? ''))"
                />
              </div>
              <div class="d-flex flex-wrap column-gap-4 mt-2">
                <BFormCheckbox
                  id="lists-favorites"
                  v-model="userLists.favorites"
                  :disabled="listsUser.disabled"
                >
                  in {{ listsUser.my }} favorites
                </BFormCheckbox>
                <BFormCheckbox
                  id="lists-unmarked"
                  v-model="userLists.unmarked"
                  :disabled="listsUser.disabled"
                >
                  in neither list
                </BFormCheckbox>
                <BFormCheckbox
                  id="lists-blocked"
                  v-model="userLists.blocked"
                  :disabled="listsUser.disabled"
                >
                  in {{ listsUser.my }} blocked list
                </BFormCheckbox>
              </div>
              <div v-if="listsProblem" id="lists-problem" class="text-danger small mt-1">
                {{ listsProblem }}
              </div>
            </BFormGroup>

            <BFormGroup id="activity-group" label="User activity:" class="mb-0">
              <template v-if="context.isAuthenticated">
                <div
                  v-for="row in activityRows"
                  :key="row.key"
                  class="activity-row position-relative border rounded p-2 pe-5 mb-2"
                >
                  <BCloseButton
                    class="activity-remove position-absolute top-0 end-0 m-2"
                    aria-label="Remove this activity"
                    @click="removeActivityRow(row.key)"
                  />
                  <div class="d-flex flex-wrap gap-2 align-items-center">
                    <BFormSelect
                      v-model="row.include"
                      class="activity-include"
                      :options="includeOptions"
                      size="sm"
                      style="width: auto"
                    />
                    <BFormSelect
                      class="activity-whose"
                      :model-value="whose(row.user)"
                      :options="rowWhoseOptions"
                      size="sm"
                      style="width: auto"
                      aria-label="Whose activity"
                      @update:model-value="(v) => setRowWhose(row, v)"
                    />
                    <BFormInput
                      v-if="!isMe(row.user)"
                      class="activity-user"
                      :model-value="userDisplay(row.user)"
                      :disabled="isAnonymousUser(row.user)"
                      placeholder="User name"
                      aria-label="User name"
                      size="sm"
                      style="width: 7rem"
                      @update:model-value="(v) => (row.user = String(v ?? ''))"
                    />
                    <BFormSelect
                      v-model="row.action"
                      class="activity-action"
                      :options="activityActions"
                      size="sm"
                      style="width: auto"
                    />
                  </div>
                  <DanceSelector
                    v-if="isVoteRow(row)"
                    v-model="row.dances"
                    :dance-list="allDances"
                  />
                  <TagCategorySelector
                    v-if="isTagRow(row)"
                    class="mt-2"
                    :model-value="row.tag ? [row.tag] : []"
                    :tag-list="tags"
                    :context="
                      row.tagDances.length ? TagContext.Dance : [TagContext.Song, TagContext.Dance]
                    "
                    choose-label="Choose a Tag"
                    search-label="Search Tags"
                    empty-label="No more tags to choose"
                    @update:model-value="(v: string[]) => (row.tag = v.at(-1))"
                  />
                  <div v-if="isTagRow(row)" class="activity-tag-dances mt-2">
                    <div class="small text-muted">On dances (optional):</div>
                    <DanceSelector v-model="row.tagDances" :dance-list="allDances" />
                  </div>
                  <div v-if="rowProblem(row)" class="activity-problem text-danger small mt-1">
                    {{ rowProblem(row) }}
                  </div>
                </div>
                <BButton
                  id="add-activity"
                  variant="outline-primary"
                  size="sm"
                  :disabled="!canAddActivity"
                  @click="addActivityRow"
                >
                  <IBiPlus /> Add user activity
                </BButton>
              </template>
              <p v-else id="activity-sign-in" class="mb-0">
                <a :href="context.getAccountLink('login')">Sign in</a> to search by the songs people
                have voted for, tagged or edited.
              </p>
              <template #description>
                <span v-if="activityOverPremium" id="activity-premium" class="text-danger">
                  Searching on more than one activity is
                  <a href="https://music4dance.blog/music4dance-help/subscriptions/"
                    >Premium content</a
                  >: remove all but one to search, or upgrade.
                </span>
                <span v-else-if="showActivityPremium" id="activity-premium">
                  More than one activity is
                  <a href="https://music4dance.blog/music4dance-help/subscriptions/"
                    >Premium content</a
                  >
                </span>
              </template>
            </BFormGroup>

            <BFormGroup
              v-if="fixedClauses.length"
              id="fixed-group"
              label="Also in this search:"
              class="mt-3 mb-0"
            >
              <div
                v-for="(clause, index) in fixedClauses"
                :key="index"
                class="fixed-clause position-relative border rounded p-2 pe-5 mb-2 bg-body-tertiary"
              >
                <BCloseButton
                  class="fixed-remove position-absolute top-0 end-0 m-2"
                  aria-label="Remove this from the search"
                  @click="removeFixedClause(index)"
                />
                {{ fixedClauseText(clause) }}
              </div>
              <template #description>
                <span v-if="context.isAuthenticated" id="fixed-note">
                  The form can't change these. Remove any you don't want.
                </span>
                <span v-else id="fixed-note">
                  <a :href="context.getAccountLink('login')">Sign in</a> to change these, or remove
                  any you don't want.<template v-if="fixedNeedsSignIn">
                    The ones that say "I" need you to sign in to search.</template
                  >
                </span>
              </template>
            </BFormGroup>
          </div>
        </BFormGroup>

        <BFormGroup
          id="services-group"
          class="mx-2 mb-2"
          label="Available on:"
          label-for="services"
        >
          <BFormCheckboxGroup id="services" v-model="services">
            <BFormCheckbox value="I">ITunes</BFormCheckbox>
            <BFormCheckbox value="S">Spotify</BFormCheckbox>
            <BFormCheckbox v-if="context.isAdmin" value="R">ISRC (R)</BFormCheckbox>
          </BFormCheckboxGroup>
        </BFormGroup>

        <BFormGroup
          v-if="context.isAdmin"
          id="exclude-services-group"
          class="mx-2 mb-2"
          label="Exclude if available on:"
          label-for="exclude-services"
        >
          <BFormCheckboxGroup id="exclude-services" v-model="excludeServices">
            <BFormCheckbox value="I">ITunes</BFormCheckbox>
            <BFormCheckbox value="S">Spotify</BFormCheckbox>
            <BFormCheckbox value="R">ISRC (R)</BFormCheckbox>
          </BFormCheckboxGroup>
        </BFormGroup>

        <BFormGroup id="bonuses-group" class="mx-2 mb-2" label="Bonus content:" label-for="bonuses">
          <BFormCheckboxGroup id="bonuses" v-model="bonuses">
            <BFormCheckbox value="P">Not found in any publisher catalog</BFormCheckbox>
            <BFormCheckbox value="D">Not categorized by dance</BFormCheckbox>
            <BFormCheckbox value="U">Not confirmed by a dancer</BFormCheckbox>
          </BFormCheckboxGroup>
          <template #description>
            <a href="https://music4dance.blog/music4dance-help/subscriptions/">Premium content</a>
          </template>
        </BFormGroup>

        <BFormGroup id="sort-group" label="Sort By:" label-for="sort">
          <BFormSelect id="sort" v-model="sortId" :options="sortOptions" required />
          <BFormRadioGroup id="sort-order" v-model="sortDirection" name="sort-order" class="my-2">
            <BFormRadio value="asc"
              >Ascending (A-Z, Slow-Fast, Newest-Oldest, Shortest-Longest)</BFormRadio
            >
            <BFormRadio value="desc"
              >Descending (Z-A, Fast-Slow, Oldest-Newest, Longest-Shortest)</BFormRadio
            >
          </BFormRadioGroup>
        </BFormGroup>

        <BAlert :model-value="true" variant="success">
          {{ songFilter.description }}
        </BAlert>

        <div class="d-flex justify-content-between w-100 mx-1 mb-2">
          <BButton type="reset" variant="secondary">Reset</BButton>
          <div class="d-flex gap-2">
            <CopyLinkButton :url="resultsLink" label="Copy Link to This Search" />
            <BButton type="submit" variant="primary">Submit</BButton>
          </div>
        </div>
      </BForm>
      <BCard v-if="showDiagnostics" class="mt-3" header="Form Data Result">
        <pre class="m-0">
searchString = {{ keyWords }}
dances = {{ dances }}
danceQueryItems = {{ danceQueryItems }}
danceConnector = {{ danceConnector }}
scopeDanceId = {{ scopeDanceId }}
excludeDanceTags = {{ excludeDanceTags }}
tempoMin = {{ tempoMin }}
tempoMax = {{ tempoMax }}
lengthMin = {{ lengthMin }}
lengthMax = {{ lengthMax }}
userLists = {{ userLists }}
activityRows = {{ activityRows }}
services = {{ services }}
excludeServices = {{ excludeServices }}
sort = {{ sortId }}
order = {{ sortDirection }}
bonus = {{ bonuses }}
tags = {{ tagString }}

filter = {{ songFilter }}
query = {{ songFilter.query }}
        </pre>
      </BCard>
    </div>
  </PageFrame>
</template>
