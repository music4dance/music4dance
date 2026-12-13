<script setup lang="ts">
import { artistPageUrl } from "@/models/ArtistNames";
import { SiteSearchModel } from "@/models/SiteSearchModel";
import { TypedJSON } from "typedjson";

declare const model_: string;
const model = TypedJSON.parse(model_, SiteSearchModel)!;
const search = model.search ?? "";
</script>

<template>
  <PageFrame id="app">
    <h1>
      Search Results: {{ model.artist ?? search }}
      <small v-if="model.artist" class="fs-5 fw-normal"
        >(<a :href="artistPageUrl(model.artist)">artist page</a>)</small
      >
    </h1>
    <SongResults :search="search" />
    <PageResults :search="search" />
    <PostResults :search="search" />
    <HelpResults :search="search" />
  </PageFrame>
</template>
