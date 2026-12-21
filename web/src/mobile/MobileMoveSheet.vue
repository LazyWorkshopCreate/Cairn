<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { FileNode } from '../api'
import type { FileLevels } from '../workbench/fileLevels'
import UiIcon from '../shared/UiIcon.vue'
import { errorText } from '../desktop/errors'
import { canHaveChildNodes } from '../workbench/fileKind'
import { isInvalidMoveTarget } from '../workbench/treeMove'
import BottomSheet from './BottomSheet.vue'

interface FolderCrumb {
  id: string
  name: string
  path: string
}

const props = defineProps<{
  open: boolean
  levels: FileLevels
  chooseDestination?: boolean
  workspaceId: string
  rootId: string
  workspaceName: string
  movingNode: FileNode | null
  busy?: boolean
}>()

const emit = defineEmits<{
  close: []
  select: [target: { parentId: string; parentPath: string }]
}>()

const trail = ref<FolderCrumb[]>([])
const containers = ref<FileNode[]>([])
const loading = ref(false)
const loadError = ref('')

const currentTarget = computed<FolderCrumb>(() =>
  trail.value[trail.value.length - 1] ?? {
    id: props.rootId,
    name: props.workspaceName || '根目录',
    path: '',
  },
)

const canConfirmMove = computed(() => {
  const node = props.movingNode
  if (props.busy || loading.value || loadError.value || !currentTarget.value.id) return false
  if (props.chooseDestination) return true
  if (!node) return false
  if (currentTarget.value.id === node.parentId) return false
  return !isInvalidMoveTarget(node, {
    id: currentTarget.value.id,
    path: currentTarget.value.path,
    kind: 0,
  })
})

let request = 0
async function loadFolder(parentId: string, parentPath: string) {
  if (!props.workspaceId) return
  const current = ++request
  loading.value = true
  loadError.value = ''
  containers.value = []
  try {
    const nodes = await props.levels.read(parentPath ? { id: parentId, path: parentPath } : null)
    if (current !== request) return
    if (!nodes) throw new Error('目录已变化，请重试。')
    if (!parentPath && trail.value[0]) trail.value[0].id = props.levels.rootId.value
    containers.value = nodes.filter(item => canHaveChildNodes(item.kind))
  } catch (cause) {
    if (current === request) loadError.value = errorText(cause, '读取目录列表失败。')
  } finally {
    if (current === request) loading.value = false
  }
}

watch(
  () => [props.open, props.workspaceId, props.movingNode?.id, props.chooseDestination],
  async ([isOpen]) => {
    request++
    if (!isOpen) { trail.value = []; containers.value = []; loading.value = false; loadError.value = ''; return }
    trail.value = [{
      id: props.rootId,
      name: props.workspaceName || '根目录',
      path: '',
    }]
    await loadFolder(props.rootId, '')
  },
  { immediate: true },
)

function openCrumb(index: number) {
  const nextTrail = trail.value.slice(0, index + 1)
  trail.value = nextTrail
  const target = nextTrail[nextTrail.length - 1]
  void loadFolder(target.id, target.path)
}

function enterContainer(item: FileNode) {
  if (!props.chooseDestination && (!props.movingNode || isInvalidMoveTarget(props.movingNode, item))) return
  trail.value = [...trail.value, { id: item.id, name: item.name, path: item.path }]
  void loadFolder(item.id, item.path)
}

function confirmMove() {
  if (!canConfirmMove.value) return
  emit('select', {
    parentId: currentTarget.value.id,
    parentPath: currentTarget.value.path,
  })
}
</script>

<template>
  <BottomSheet
    :open="open"
    :title="chooseDestination ? '选择目标位置' : movingNode ? `移动「${movingNode.name}」` : '移动到文件夹'"
    :description="chooseDestination ? '选择放置新文件的目录或父页面。' : '选择目标文件夹或父级页面，禁止移入自身或子目录。'"
    @close="emit('close')"
  >
    <div class="move-sheet">
      <nav class="move-sheet-breadcrumbs" aria-label="目标目录路径">
        <button
          v-for="(crumb, index) in trail"
          :key="crumb.id || `root-${index}`"
          type="button"
          class="move-sheet-crumb"
          :class="{ active: index === trail.length - 1 }"
          @click="openCrumb(index)"
        >
          {{ index === 0 ? '根目录' : crumb.name }}
        </button>
      </nav>

      <p v-if="loadError" class="form-error" role="alert">
        {{ loadError }}
        <button type="button" class="secondary-button" @click="loadFolder(currentTarget.id, currentTarget.path)">重试</button>
      </p>
      <p v-else-if="loading" class="mobile-action-note">正在载入子目录…</p>
      <div v-else class="move-sheet-list">
        <button
          v-for="item in containers"
          :key="item.id"
          type="button"
          class="mobile-action move-sheet-item"
          :disabled="!chooseDestination && (!movingNode || isInvalidMoveTarget(movingNode, item))"
          @click="enterContainer(item)"
        >
          <UiIcon :name="item.kind === 0 ? 'folder' : 'file'" :size="16" />
          <span class="move-sheet-name">{{ item.name }}</span>
          <span v-if="movingNode && isInvalidMoveTarget(movingNode, item)" class="move-sheet-badge">
            {{ item.id === movingNode.id ? '当前项目' : '子目录' }}
          </span>
          <span v-else-if="movingNode?.parentId === item.id" class="move-sheet-badge">当前位置</span>
          <UiIcon v-else name="right" :size="15" />
        </button>
        <p v-if="!containers.length" class="mobile-action-note">该目录下没有可选的子文件夹或父页面。</p>
      </div>
    </div>
    <template #footer>
      <button
        type="button"
        class="primary-button wide move-sheet-confirm"
        :disabled="!canConfirmMove"
        @click="confirmMove"
      >
        {{
          chooseDestination ? `选择「${trail.length <= 1 ? '根目录' : currentTarget.name}」` :
          movingNode?.parentId === currentTarget.id
            ? `当前已位于「${trail.length <= 1 ? '根目录' : currentTarget.name}」`
            : `移动到「${trail.length <= 1 ? '根目录' : currentTarget.name}」`
        }}
      </button>
    </template>
  </BottomSheet>
</template>

<style scoped>
.move-sheet {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 10px;
}
.move-sheet-breadcrumbs {
  display: flex;
  align-items: center;
  gap: 6px;
  overflow-x: auto;
  padding-bottom: 2px;
}
.move-sheet-crumb {
  flex: none;
  min-height: var(--tap-min, 44px);
  padding: 6px 12px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: #f7f9f8;
  color: var(--ink-2, #353b44);
  font-size: 14px;
  font-weight: 600;
}
.move-sheet-crumb.active {
  border-color: var(--accent, #0b6b5f);
  background: var(--accent-soft, #edf4f1);
  color: var(--accent, #0b6b5f);
}
.move-sheet-list {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 2px;
}
.move-sheet-list .move-sheet-item {
  display: flex;
  align-items: center;
  text-align: left;
  gap: 9px;
  min-height: 44px;
  padding: 7px 10px;
  color: var(--ink-2);
  background: var(--surface);
  border: 0;
  border-radius: 6px;
  font-size: 14px;
}
.move-sheet-item:enabled:hover { background: var(--accent-soft); color: var(--accent); }
.move-sheet-item:disabled { opacity: .68; }
.move-sheet-item svg {
  flex: none;
  color: var(--muted);
}
.move-sheet-name {
  flex: 1;
  min-width: 0;
  overflow-wrap: anywhere;
}
.move-sheet-badge {
  flex: none;
  font-size: 12px;
  color: var(--ink-2);
  padding: 2px 8px;
  border-radius: 999px;
  background: #f3f5f6;
}
.move-sheet-confirm {
  min-height: var(--tap-primary, 48px);
  white-space: normal;
  overflow-wrap: anywhere;
  height: auto;
  font-size: 15px;
}
</style>
