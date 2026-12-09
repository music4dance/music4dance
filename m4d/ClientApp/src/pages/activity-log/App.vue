<script setup lang="ts">
import { computed, ref } from "vue";
import { TypedJSON } from "typedjson";
import type { BvEvent, TableFieldRaw } from "bootstrap-vue-next";
import { ActivityLogPageModel, ActivityLogEntry } from "./ActivityLogPageModel";
import { adminTrail } from "@/config/adminNav";

const breadcrumbs = adminTrail("users", "Activity Log");

declare const model_: string;

const model: ActivityLogPageModel = TypedJSON.parse(model_, ActivityLogPageModel)!;

// --- Filters ---
const typeFilter = ref<string | null>(model.actionType ?? null);
const userFilter = ref(model.userName ?? "");
const isFiltered = computed(() => !!model.actionType || !!model.userName);

// The server caches the action list, so the current filter (from a hand-edited URL or an
// action newer than the cache) may be missing; keep it listed so the dropdown isn't blank.
const typeOptions = computed(() => {
  const types = model.actionTypes ?? [];
  const current = model.actionType;
  const all = current && !types.includes(current) ? [...types, current].sort() : types;
  return [{ value: null, text: "All actions" }, ...all.map((t) => ({ value: t, text: t }))];
});

// --- URL builders ---
function buildUrl(p: number, type?: string | null, user?: string | null): string {
  const params = new URLSearchParams();
  if (p > 1) params.set("page", String(p));
  if (type) params.set("type", type);
  const trimmedUser = user?.trim();
  if (trimmedUser) params.set("user", trimmedUser);
  const query = params.toString();
  return "/ActivityLog/Index" + (query ? "?" + query : "");
}

function pageUrl(p: number): string {
  return buildUrl(p, model.actionType, model.userName);
}

function applyFilters(): void {
  window.location.href = buildUrl(1, typeFilter.value, userFilter.value);
}

function clearFilters(): void {
  window.location.href = buildUrl(1);
}

// --- Table fields ---
const fields: Exclude<TableFieldRaw<ActivityLogEntry>, string>[] = [
  { key: "id" as keyof ActivityLogEntry, label: "Id", sortable: false },
  { key: "date" as keyof ActivityLogEntry, label: "Date", sortable: false },
  { key: "userName" as keyof ActivityLogEntry, label: "User Name", sortable: false },
  { key: "action" as keyof ActivityLogEntry, label: "Action", sortable: false },
  { key: "details" as keyof ActivityLogEntry, label: "Details", sortable: false },
];

const editPageNumber = ref(model.page);

function onPageClick(event: BvEvent, pageNum: number): void {
  event.preventDefault();
  window.location.href = pageUrl(pageNum);
}

function goToPage(): void {
  let page = editPageNumber.value;
  if (typeof page !== "number" || isNaN(page)) {
    editPageNumber.value = model.page;
    return;
  }
  page = Math.floor(page);
  if (page < 1) page = 1;
  if (page > model.totalPages) page = model.totalPages;
  editPageNumber.value = page;
  if (page !== model.page) {
    window.location.href = pageUrl(page);
  }
}

function formatDate(dateStr: string | undefined): string {
  if (!dateStr) return "";
  return new Date(dateStr).toLocaleString("en-US", {
    month: "numeric",
    day: "numeric",
    year: "numeric",
    hour: "numeric",
    minute: "2-digit",
    timeZone: "UTC",
  });
}
</script>

<template>
  <PageFrame id="app" title="Activity Log" :breadcrumbs="breadcrumbs">
    <!-- Filters -->
    <BForm
      id="activity-log-filters"
      class="row g-2 align-items-end mb-3"
      @submit.prevent="applyFilters"
    >
      <BCol sm="4" md="3">
        <label for="filter-type" class="form-label small mb-0">Action</label>
        <BFormSelect id="filter-type" v-model="typeFilter" :options="typeOptions" size="sm" />
      </BCol>
      <BCol sm="4" md="3">
        <label for="filter-user" class="form-label small mb-0">User name (exact)</label>
        <BFormInput
          id="filter-user"
          v-model="userFilter"
          size="sm"
          placeholder="Any user"
          autocomplete="off"
        />
      </BCol>
      <BCol sm="auto">
        <BButton type="submit" size="sm" variant="primary">Filter</BButton>
        <BButton v-if="isFiltered" size="sm" variant="link" @click="clearFilters">Clear</BButton>
      </BCol>
      <BCol v-if="model.totalCount !== undefined" sm="auto" class="ms-auto small text-muted">
        {{ model.totalCount }} {{ model.totalCount === 1 ? "entry" : "entries" }}
      </BCol>
    </BForm>

    <!-- Activity log table -->
    <BTable
      id="activity-log-table"
      :fields="fields"
      :items="model.entries"
      striped
      show-empty
      :empty-text="isFiltered ? 'No entries match these filters.' : 'No entries.'"
      class="table-songs col-sm"
    >
      <template #cell(date)="{ item }">{{ formatDate(item.date) }}</template>
      <template #cell(userName)="{ item }">
        <span v-if="item.userName">{{ item.userName }}</span>
        <span v-else class="text-muted">no user</span>
      </template>
    </BTable>

    <!-- Pagination -->
    <BRow v-if="model.totalPages > 1" class="mt-3">
      <BCol md="8">
        <BPagination
          v-model="editPageNumber"
          :total-rows="model.totalPages"
          :per-page="1"
          limit="9"
          first-number
          last-number
          aria-label="Activity log pages"
          @page-click="onPageClick"
        />
      </BCol>
      <BCol md="4">
        Page
        <input
          v-model.number="editPageNumber"
          type="number"
          step="1"
          :min="1"
          :max="model.totalPages"
          class="form-control form-control-sm d-inline-block"
          style="width: 4em"
          aria-label="Page number"
          @keydown.enter="goToPage"
          @blur="goToPage"
        />
        of {{ model.totalPages }}
      </BCol>
    </BRow>
  </PageFrame>
</template>
