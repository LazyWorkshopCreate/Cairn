<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import TextDiffViewer from './TextDiffViewer.vue'

const props = withDefaults(
  defineProps<{
    open: boolean
    title?: string
    fileName: string
    language?: 'markdown' | 'html' | 'plain'
    serverContent: string
    localContent: string
    baseContent?: string | null
    baseLabel?: string
    serverLabel?: string
    localLabel?: string
    loading?: boolean
    busy?: boolean
    resolutionDisabled?: boolean
    error?: string
    compact?: boolean
    allowSaveCopy?: boolean
    closeLabel?: string
    reloadLabel?: string
    saveCopyLabel?: string
    overwriteLabel?: string
    /** 桌面冲突的默认目标文件名（副本/改名），用户可在弹窗内编辑。 */
    defaultTargetName?: string
    /** 另存副本可选的目标目录（含携带真实根节点 ID 的工作空间根目录）。 */
    destinations?: { nodeId: string; name: string }[]
    /** 原父目录已不可用时，要求用户显式确认落点。 */
    destinationRequired?: boolean
    /** 默认选中的目标目录 ID（工作空间根目录也使用真实节点 ID）。 */
    defaultDestinationId?: string | null
  }>(),
  {
    title: '保存冲突：服务器已有新版本',
    language: 'markdown',
    baseContent: null,
    baseLabel: '共同基线',
    serverLabel: '服务器最新版',
    localLabel: '我的未保存修改',
    loading: false,
    busy: false,
    error: '',
    compact: false,
    allowSaveCopy: false,
    closeLabel: '回到编辑器手动合并',
    reloadLabel: '使用服务器最新版本覆盖本地',
    saveCopyLabel: '另存为本地副本',
    overwriteLabel: '保留我的修改并覆盖保存',
    defaultTargetName: '',
    destinations: () => [],
    destinationRequired: false,
    defaultDestinationId: null,
  },
)

const emit = defineEmits<{
  close: []
  reloadServer: []
  overwriteLocal: [targetName: string]
  saveCopy: [targetName: string, parentId: string | null]
}>()

type ConflictPair = 'local-vs-server' | 'base-vs-local' | 'base-vs-server'
const activePair = ref<ConflictPair>('local-vs-server')
const targetName = ref('')
const destinationId = ref('')

const hasBase = computed(() => props.baseContent !== null && props.baseContent !== undefined)
const trimmedTargetName = computed(() => targetName.value.trim())
const targetNameInvalid = computed(() => props.allowSaveCopy && trimmedTargetName.value.length === 0)
/** 选中项必须是服务器给出的真实目录 ID：空值或已被删除的 ID 不允许提交。 */
const destinationParentId = computed<string | null>(() => destinationId.value || null)
const destinationInvalid = computed(() => {
  if (!props.allowSaveCopy) return false
  if (!props.destinations.length) return props.destinationRequired
  return !props.destinations.some(destination => destination.nodeId === destinationId.value)
})

function preferredDestination(): string {
  const preferred = props.defaultDestinationId
  if (preferred && props.destinations.some(destination => destination.nodeId === preferred)) {
    return preferred
  }
  return props.destinations[0]?.nodeId ?? ''
}

const pairTexts = computed(() => {
  if (activePair.value === 'base-vs-local' && hasBase.value) {
    return {
      a: props.baseContent ?? '',
      b: props.localContent,
      aLabel: props.baseLabel,
      bLabel: props.localLabel,
    }
  }
  if (activePair.value === 'base-vs-server' && hasBase.value) {
    return {
      a: props.baseContent ?? '',
      b: props.serverContent,
      aLabel: props.baseLabel,
      bLabel: props.serverLabel,
    }
  }
  return {
    a: props.serverContent,
    b: props.localContent,
    aLabel: props.serverLabel,
    bLabel: props.localLabel,
  }
})

watch(() => props.open, open => {
  if (open) {
    activePair.value = 'local-vs-server'
    targetName.value = props.defaultTargetName
    destinationId.value = preferredDestination()
  }
}, { immediate: true })

// 冲突正文异步加载后文件名才可用时补默认值，但不覆盖用户已经编辑过的名字。
watch(() => props.defaultTargetName, name => {
  if (props.open && !targetName.value) targetName.value = name
})

watch(() => props.defaultDestinationId, () => {
  if (props.open && !destinationId.value) destinationId.value = preferredDestination()
})

// 目标列表异步到达（parentAvailable=false 时默认落到携带真实根 ID 的“工作空间根目录”）。
watch(() => props.destinations, list => {
  if (props.open && !destinationId.value && list.length) {
    destinationId.value = preferredDestination()
  }
})
</script>

<template>
  <ElDialog
    :model-value="open"
    :fullscreen="compact"
    :class="{ 'mobile-fullscreen-dialog': compact }"
    :title="`${title} — ${fileName}`"
    width="min(96vw, 1100px)"
    @update:model-value="value => { if (!value) emit('close') }"
  >
    <div class="conflict-diff-body" :class="{ 'is-compact': compact }">
      <p class="conflict-hint">
        你在本地编辑期间，服务器文件已被更新。你的修改目前完整保留，请选择对比后如何处理：
      </p>

      <template v-if="allowSaveCopy">
        <label class="conflict-target-name" for="conflict-target-name">
          <span>目标文件名</span>
          <input id="conflict-target-name" v-model="targetName" maxlength="200" autocomplete="off" />
        </label>
        <label v-if="destinations.length" class="conflict-target-name" for="conflict-destination">
          <span>保存到</span>
          <select id="conflict-destination" v-model="destinationId">
            <option v-for="destination in destinations" :key="destination.nodeId"
              :value="destination.nodeId">{{ destination.name }}</option>
          </select>
        </label>
        <p v-if="destinationRequired" class="conflict-target-hint" role="status">
          原所在文件夹已被删除或不可写，请选择一个新的保存位置。
        </p>
        <p class="conflict-target-hint">
          “另存为副本”会使用该名称；同级出现同名节点时，“覆盖为本地版本”会先把本地版本改成该名称再写回。
        </p>
      </template>

      <div v-if="hasBase" class="conflict-tabs" role="tablist" aria-label="三方冲突对比视角">
        <button
          type="button"
          role="tab"
          :aria-selected="activePair === 'local-vs-server'"
          class="conflict-tab-btn"
          :class="{ active: activePair === 'local-vs-server' }"
          @click="activePair = 'local-vs-server'"
        >{{ localLabel }} vs {{ serverLabel }}</button>
        <button
          type="button"
          role="tab"
          :aria-selected="activePair === 'base-vs-local'"
          class="conflict-tab-btn"
          :class="{ active: activePair === 'base-vs-local' }"
          @click="activePair = 'base-vs-local'"
        >{{ baseLabel }} vs {{ localLabel }}</button>
        <button
          type="button"
          role="tab"
          :aria-selected="activePair === 'base-vs-server'"
          class="conflict-tab-btn"
          :class="{ active: activePair === 'base-vs-server' }"
          @click="activePair = 'base-vs-server'"
        >{{ baseLabel }} vs {{ serverLabel }}</button>
      </div>

      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      <div v-if="loading" class="conflict-loading" role="status">正在读取最新版本原文以生成对比…</div>
      <div v-else class="conflict-viewer-wrap">
        <TextDiffViewer
          :base-text="pairTexts.a"
          :target-text="pairTexts.b"
          :base-label="pairTexts.aLabel"
          :target-label="pairTexts.bLabel"
          :language="language"
          :compact="compact"
          :initial-mode="compact ? 'unified' : 'split'"
          :initial-collapse-unchanged="false"
        />
      </div>
    </div>

    <template #footer>
      <div class="conflict-footer-actions" :class="{ 'is-compact': compact }">
        <button type="button" class="secondary-button" :disabled="busy" @click="emit('close')">
          {{ closeLabel }}
        </button>
        <button type="button" class="secondary-button" :disabled="busy || loading || resolutionDisabled" @click="emit('reloadServer')">
          {{ reloadLabel }}
        </button>
        <button
          v-if="allowSaveCopy"
          type="button"
          class="secondary-button"
          :disabled="busy || loading || targetNameInvalid || destinationInvalid"
          @click="emit('saveCopy', trimmedTargetName, destinationParentId)"
        >
          {{ saveCopyLabel }}
        </button>
        <button type="button" class="primary-button" :disabled="busy || loading || resolutionDisabled || targetNameInvalid" @click="emit('overwriteLocal', trimmedTargetName)">
          {{ busy ? '正在提交…' : overwriteLabel }}
        </button>
      </div>
    </template>
  </ElDialog>
</template>

<style scoped>
.conflict-diff-body {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.conflict-hint {
  margin: 0;
  font-size: 13px;
  color: #384a45;
}
.conflict-target-name {
  display: flex;
  flex-direction: column;
  gap: 4px;
  font-size: 12px;
  color: #5b716b;
}
.conflict-target-name input {
  width: 100%;
  box-sizing: border-box;
}
.conflict-target-hint {
  margin: 0;
  font-size: 12px;
  line-height: 1.5;
  color: #5b716b;
}
.conflict-tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.conflict-tab-btn {
  min-height: 34px;
  padding: 6px 12px;
  border: 1px solid #c9d6d2;
  border-radius: 6px;
  background: #fff;
  color: #18332d;
  font-size: 12px;
  cursor: pointer;
}
.conflict-tab-btn.active {
  border-color: #165e3b;
  background: #e8f5ee;
  color: #165e3b;
  font-weight: 600;
}
.conflict-loading {
  padding: 24px;
  text-align: center;
  color: #5b716b;
  font-size: 13px;
}
.conflict-viewer-wrap {
  height: min(56vh, 520px);
}
.conflict-footer-actions {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 8px;
}
@media (max-width: 760px) {
  .conflict-tab-btn { min-height: var(--ctrl-h, 44px); padding: 8px 12px; }
}
.conflict-diff-body.is-compact {
  min-height: 100%;
}
.conflict-diff-body.is-compact .conflict-tabs {
  flex-wrap: nowrap;
  overflow-x: auto;
  padding-bottom: 2px;
}
.conflict-diff-body.is-compact .conflict-tab-btn,
[data-layout="compact"] .conflict-tab-btn {
  flex: none;
  min-height: var(--ctrl-h, 44px);
  padding: 8px 12px;
  font-size: 13px;
}
.conflict-diff-body.is-compact .conflict-viewer-wrap {
  height: min(52dvh, 480px);
}
.conflict-footer-actions.is-compact {
  display: grid;
  grid-template-columns: 1fr;
  gap: 8px;
}
.conflict-footer-actions.is-compact button {
  width: 100%;
  min-height: var(--tap-primary, 48px);
}
</style>
