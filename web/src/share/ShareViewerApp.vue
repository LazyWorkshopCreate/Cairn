<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'
import PreviewContentViewer from '../preview/PreviewContentViewer.vue'
import type { PreviewContentPayload } from '../preview/documentEnhancer'
import { mountShareFrame } from './shareFrame'

const payload = ref<PreviewContentPayload | null>(null)
let cleanup: (() => void) | null = null

onMounted(() => {
  const frame = document.getElementById('knowledge-share-frame')
  if (frame instanceof HTMLIFrameElement) {
    cleanup = mountShareFrame(frame, {
      onOpenContent: next => {
        payload.value = next
      }
    })
  }
})

onBeforeUnmount(() => {
  cleanup?.()
  cleanup = null
})
</script>

<template>
  <PreviewContentViewer
    :open="payload !== null"
    :payload="payload"
    @close="payload = null"
  />
</template>
