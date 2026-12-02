<script setup lang="ts">
// The Admin dropdown: "Admin index", then one collapsible header per section of adminNav.
// One section is open at a time; clicking a header toggles it without closing the dropdown.
// The page you're on opens its own section; otherwise the last section you opened (this tab)
// stays open.
import { ref } from "vue";
import { adminIndexHref, adminNav, findAdminSection } from "@/config/adminNav";
import { safeSessionStorage } from "@/helpers/SafeStorage";

const storageKey = "admin-menu-section";

const openKey = ref<string | null>(
  findAdminSection(window.location.pathname)?.key ?? safeSessionStorage.getItem(storageKey),
);

function toggle(key: string): void {
  openKey.value = openKey.value === key ? null : key;
  if (openKey.value) {
    safeSessionStorage.setItem(storageKey, openKey.value);
  } else {
    safeSessionStorage.removeItem(storageKey);
  }
}
</script>

<template>
  <BNavItemDropdown id="admin-menu" text="Admin" auto-close="outside">
    <BDropdownItem :href="adminIndexHref">Admin index</BDropdownItem>
    <template v-for="section in adminNav" :key="section.key">
      <BDropdownItemButton
        :id="`admin-section-${section.key}`"
        class="admin-menu-section"
        :aria-expanded="openKey === section.key"
        @click="toggle(section.key)"
      >
        <IBiChevronDown v-if="openKey === section.key" class="admin-menu-chevron" />
        <IBiChevronRight v-else class="admin-menu-chevron" />
        {{ section.title }}
      </BDropdownItemButton>
      <template v-if="openKey === section.key">
        <BDropdownItem
          v-for="item in section.items"
          :key="item.href"
          :href="item.href"
          class="admin-menu-item"
          >{{ item.title }}</BDropdownItem
        >
      </template>
    </template>
  </BNavItemDropdown>
</template>

<style scoped>
.admin-menu-section :deep(.dropdown-item) {
  font-weight: 600;
}

.admin-menu-chevron {
  width: 0.75em;
  height: 0.75em;
  margin-right: 0.25rem;
}

.admin-menu-item :deep(.dropdown-item) {
  padding-left: 2.25rem;
}
</style>
