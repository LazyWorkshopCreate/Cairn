<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { isDesktopShell } from '../platform'
import {
  checkForDesktopUpdates,
  desktopUpdateState,
  getDesktopAppInfo,
  openDesktopUpdateDownload,
} from './updates'

const manualChecked = ref(false)
const shell = computed(() => isDesktopShell())
const checking = computed(() => desktopUpdateState.status === 'checking')
const versionLabel = computed(() =>
  desktopUpdateState.currentVersion ? `客户端版本 v${desktopUpdateState.currentVersion}` : '客户端版本',
)

const hasUpdate = computed(() =>
  (desktopUpdateState.status === 'available' || desktopUpdateState.status === 'required')
  && Boolean(desktopUpdateState.latestVersion)
  && Boolean(desktopUpdateState.downloadUrl),
)

const feedbackText = computed(() => {
  if (desktopUpdateState.downloadFeedback) return desktopUpdateState.downloadFeedback
  if (checking.value) return '正在检查更新…'
  if (hasUpdate.value) {
    const prefix = desktopUpdateState.status === 'required'
      ? `需升级至 v${desktopUpdateState.latestVersion}`
      : `发现新版 v${desktopUpdateState.latestVersion}`
    return desktopUpdateState.notes ? `${prefix} · ${desktopUpdateState.notes}` : prefix
  }
  if (!manualChecked.value) return ''
  if (desktopUpdateState.status === 'up_to_date') return '已是最新版'
  if (desktopUpdateState.status === 'error') return '暂无法联网检查'
  if (desktopUpdateState.status === 'unavailable') return '暂未获取到当前平台的可用安装包'
  return ''
})

async function handleCheck() {
  if (!shell.value || checking.value) return
  manualChecked.value = true
  await checkForDesktopUpdates({ force: true })
}

async function handleDownload() {
  await openDesktopUpdateDownload()
}

onMounted(() => {
  if (!shell.value) return
  void getDesktopAppInfo().catch(() => {})
})
</script>

<template>
  <section v-if="shell" class="desktop-version-card" aria-labelledby="desktop-version-title">
    <div class="desktop-version-info">
      <strong id="desktop-version-title">{{ versionLabel }}</strong>
      <span
        v-if="feedbackText"
        class="desktop-version-feedback"
        :class="{
          highlight: hasUpdate && !desktopUpdateState.downloadError,
          error: desktopUpdateState.status === 'error' || desktopUpdateState.downloadError,
        }"
        role="status"
      >
        {{ feedbackText }}
      </span>
    </div>
    <div class="desktop-version-actions">
      <button
        v-if="hasUpdate"
        type="button"
        class="primary-button"
        :disabled="desktopUpdateState.downloading"
        @click="handleDownload"
      >
        {{ desktopUpdateState.downloading ? '下载中…' : '下载新版' }}
      </button>
      <button
        type="button"
        class="secondary-button"
        :disabled="checking"
        @click="handleCheck"
      >
        {{ checking ? '检查中…' : '检查更新' }}
      </button>
    </div>
  </section>
</template>

<style scoped>
.desktop-version-card {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px 16px;
  padding: 12px 14px;
  margin-bottom: 16px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface, #ffffff);
}

.desktop-version-info {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 6px 12px;
  min-width: 0;
}

.desktop-version-feedback {
  color: var(--muted);
  font-size: var(--ctrl-meta-font, 12px);
}

.desktop-version-feedback.highlight {
  color: #086d5f;
  font-weight: 600;
}

.desktop-version-feedback.error {
  color: #b42318;
}

.desktop-version-actions {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: none;
}

.desktop-version-actions button {
  min-height: var(--ctrl-btn-icon, 28px);
  padding: 4px 12px;
  font-size: var(--ctrl-font, 12px);
}

[data-layout="compact"] .desktop-version-card {
  flex-direction: column;
  align-items: stretch;
}

[data-layout="compact"] .desktop-version-actions {
  justify-content: flex-end;
}
</style>
