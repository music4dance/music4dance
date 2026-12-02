<script setup lang="ts">
// The admin index (/Admin). It renders the same tree as the Admin dropdown, from
// src/config/adminNav.ts. Each section has an anchor (/Admin#<key>) that the section
// breadcrumb on every admin page links to.
import { adminNav } from "@/config/adminNav";
import { type BreadCrumbItem, homeCrumb } from "@/models/BreadCrumbItem";

const title = "Administration";
const breadcrumbs: BreadCrumbItem[] = [homeCrumb, { text: title, active: true }];
</script>

<template>
  <PageFrame id="app" :title="title" :breadcrumbs="breadcrumbs">
    <BRow>
      <BCol v-for="section in adminNav" :key="section.key" lg="6" class="mb-4">
        <section :id="section.key" :aria-labelledby="`${section.key}-title`">
          <h2 :id="`${section.key}-title`" class="h4">{{ section.title }}</h2>
          <ul class="list-unstyled ms-2">
            <li v-for="item in section.items" :key="item.href" class="mb-2">
              <a :href="item.href">{{ item.title }}</a>
              <div v-if="item.description" class="text-body-secondary small">
                {{ item.description }}
              </div>
            </li>
          </ul>
        </section>
      </BCol>
    </BRow>
  </PageFrame>
</template>
