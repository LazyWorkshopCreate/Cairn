<script setup lang="ts">
import { computed } from 'vue'
import { isDesktopShell } from '../platform'
import {
  desktopUpdateState,
  dismissDesktopUpdate,
  openDesktopUpdateDownload,
} from './updates'

const visible = computed(() =>
  isDesktopShell()
  && (desktopUpdateState.status === 'available' || desktopUpdateState.status === 'required')
  && !desktopUpdateState.dismissed
  && Boolean(desktopUpdateState.latestVersion)
  && Boolean(desktopUpdateState.currentVersion)
  && Boolean(desktopUpdateState.downloadUrl),
)

const isRequired = computed(() => desktopUpdateState.status === 'required')

const headline = computed(() => {
  const latest = desktopUpdateState.latestVersion
  const current = desktopUpdateState.currentVersion
  return isRequired.value
    ? `请升级客户端至 v${latest}（当前 v${current}）`
    : `发现新版客户端 v${latest}（当前 v${current}）`
})

async function downloadLatest() {
  await openDesktopUpdateDownload()
}

function remindLater() {
  dismissDesktopUpdate()
}
</script>

<template>
  <div
    v-if="visible"
    class="desktop-update-banner"
    :class="{ required: isRequired }"
    role="status"
    aria-live="polite"
  >
    <div class="desktop-update-copy">
      <strong>{{ headline }}</strong>
      <span v-if="desktopUpdateState.downloadFeedback" class="desktop-update-notes">{{ desktopUpdateState.downloadFeedback }}</span>
      <span v-else-if="desktopUpdateState.notes" class="desktop-update-notes">{{ desktopUpdateState.notes }}</span>
    </div>
    <div class="desktop-update-actions">
      <button type="button" class="primary-button desktop-update-download" :disabled="desktopUpdateState.downloading" @click="downloadLatest">{{ desktopUpdateState.downloading ? '下载中…' : '下载新版' }}</button>
      <button v-if="!isRequired" type="button" class="secondary-button desktop-update-dismiss" @click="remindLater">稍后提醒</button>
    </div>
  </div>
</template>

<style scoped>
.desktop-update-banner {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 8px 16px;
  border-bottom: 1px solid #b9dfd5;
  background: #edf7f4;
  color: #0e4f45;
  font-size: 13px;
}

.desktop-update-banner.required {
  border-bottom-color: #f0c4a8;
  background: #fff5ee;
  color: #8c370b;
}

.desktop-update-copy {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 6px 12px;
  min-width: 0;
}

.desktop-update-notes {
  color: inherit;
  opacity: 0.88;
}

.desktop-update-actions {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: none;
}

.desktop-update-actions button {
  min-height: var(--ctrl-btn-icon, 28px);
  padding: 4px 12px;
  font-size: var(--ctrl-font, 12px);
}

[data-layout="compact"] .desktop-update-banner {
  flex-direction: column;
  align-items: stretch;
  padding: 10px 12px;
}

[data-layout="compact"] .desktop-update-actions {
  justify-content: flex-end;
}
</style>
