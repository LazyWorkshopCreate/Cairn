<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import {
  exceedsDesktopPreviewLimit,
  fetchSharedBlob,
  isAbortError,
  isRasterImageType,
} from './attachmentPreview'

const props = defineProps<{
  fileName: string
  contentType: string
  contentPath: string
  sizeBytes: number
}>()

const host = ref<HTMLElement | null>(null)
const blobUrl = ref<string | null>(null)
const failed = ref(false)
const loading = ref(false)
let controller: AbortController | null = null
let observer: IntersectionObserver | null = null
let requested = false

const canLoad = computed(() => isRasterImageType(props.contentType)
  && !exceedsDesktopPreviewLimit(props.sizeBytes))

const badge = computed(() => {
  const dot = props.fileName.lastIndexOf('.')
  const extension = dot >= 0 ? props.fileName.slice(dot + 1) : ''
  return extension ? extension.slice(0, 4).toUpperCase() : 'FILE'
})

const state = computed(() => {
  if (blobUrl.value) return 'image'
  if (failed.value) return 'failed'
  if (loading.value) return 'loading'
  return canLoad.value ? 'idle' : 'badge'
})

function revoke() {
  if (blobUrl.value) {
    URL.revokeObjectURL(blobUrl.value)
    blobUrl.value = null
  }
}

function cancel() {
  controller?.abort()
  controller = null
  observer?.disconnect()
  observer = null
  requested = false
  loading.value = false
}

async function load() {
  if (requested || !canLoad.value || !props.contentPath) return
  requested = true
  loading.value = true
  failed.value = false
  const current = new AbortController()
  controller = current
  try {
    const blob = await fetchSharedBlob(props.contentPath, current.signal)
    if (current.signal.aborted) return
    revoke()
    blobUrl.value = URL.createObjectURL(blob)
  } catch (error) {
    if (!isAbortError(error)) failed.value = true
  } finally {
    if (controller === current) {
      controller = null
      loading.value = false
    }
  }
}

function startLazyLoad() {
  if (!canLoad.value) return
  if (typeof IntersectionObserver === 'undefined') {
    void load()
    return
  }
  observer?.disconnect()
  observer = new IntersectionObserver(entries => {
    if (entries.some(entry => entry.isIntersecting)) {
      observer?.disconnect()
      observer = null
      void load()
    }
  })
  if (host.value) observer.observe(host.value)
  else void load()
}

function reset() {
  cancel()
  revoke()
  failed.value = false
  startLazyLoad()
}

watch(() => [props.fileName, props.contentType, props.contentPath, props.sizeBytes], reset)
onMounted(startLazyLoad)
onBeforeUnmount(() => {
  cancel()
  revoke()
})
</script>

<template>
  <span
    ref="host"
    class="attachment-thumb"
    :class="'is-' + state"
    :data-thumb-state="state"
    :title="fileName"
  >
    <img v-if="blobUrl" class="thumb-image" :src="blobUrl" alt="" loading="lazy" />
    <span v-else class="thumb-badge" aria-hidden="true">{{ badge }}</span>
  </span>
</template>

<style scoped>
.attachment-thumb {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex: none;
  width: 36px;
  height: 36px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--sidebar);
  color: var(--muted);
  overflow: hidden;
}

.attachment-thumb.is-loading {
  opacity: 0.72;
}

.thumb-image {
  width: 100%;
  height: 100%;
  object-fit: cover;
  display: block;
}

.thumb-badge {
  font-size: 9px;
  font-weight: 700;
  letter-spacing: 0.02em;
  line-height: 1;
  text-transform: uppercase;
  color: var(--ink-2);
}

.attachment-thumb.is-failed .thumb-badge {
  color: var(--danger);
}

@media (max-width: 760px) {
  .attachment-thumb {
    width: 44px;
    height: 44px;
  }
}
</style>
