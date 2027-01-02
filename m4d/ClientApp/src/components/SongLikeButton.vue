<script setup lang="ts">
import { Song } from "@/models/Song";
import { computed } from "vue";

const props = withDefaults(
  defineProps<{
    song: Song;
    user?: string;
    toggleBehavior?: boolean;
    scale?: number;
  }>(),
  {
    user: undefined,
    toggleBehavior: true,
    scale: 1,
  },
);

const emit = defineEmits<{ "click-like": [songId: string] }>();

const buttonId = `like-button-${props.song.songId}`;

const state = computed(() => {
  const user = props.user;
  if (!user) {
    return undefined;
  }
  const modified = props.song.getUserModified(user);
  return modified ? modified.like : undefined;
});

// LikeButton sends anyone who isn't signed in to the login page instead
const onClick = (songId: string): void => emit("click-like", songId);
</script>

<template>
  <LikeButton
    :id="buttonId"
    :state="state"
    :authenticated="!!user"
    :title="song.title"
    :scale="scale"
    :toggle-behavior="toggleBehavior"
    @click-like="onClick"
  />
</template>
