<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { api, type FileNode } from '../api'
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
  if (!node || props.busy || loading.value) return false
  if (!currentTarget.value.id) return false
  if (currentTarget.value.id === node.parentId) return false
  return !isInvalidMoveTarget(node, {
    id: currentTarget.value.id,
    path: currentTarget.value.path,
    kind: 0,
  })
})

async function loadFolder(parentId: string, parentPath: string) {
  if (!props.workspaceId) return
  loading.value = true
  loadError.value = ''
  try {
    const query = parentId && parentId !== props.rootId
      ? `?parentId=${encodeURIComponent(parentId)}`
      : ''
    const response = await api<{
      parentId: string
      nodes: (Omit<FileNode, 'path' | 'isLeaf'> & { hasChildren: boolean })[]
    }>(`/v1/workspaces/${props.workspaceId}/files/tree${query}`)
    if (trail.value.length && !trail.value[0].id) {
      trail.value[0] = { ...trail.value[0], id: response.parentId }
    }
    containers.value = response.nodes
      .filter(item => canHaveChildNodes(item.kind))
      .map(item => ({
        ...item,
        parentId: response.parentId,
        path: parentPath ? `${parentPath}/${item.name}` : item.name,
        isLeaf: !item.hasChildren,
      }))
  } catch (cause) {
    loadError.value = errorText(cause, '读取目录列表失败。')
    containers.value = []
  } finally {
    loading.value = false
  }
}

watch(
  () => [props.open, props.movingNode?.id],
  async ([isOpen]) => {
    if (!isOpen) return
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
  if (!props.movingNode || isInvalidMoveTarget(props.movingNode, item)) return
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
    :title="movingNode ? `移动「${movingNode.name}」` : '移动到文件夹'"
    description="选择目标文件夹或父级页面，禁止移入自身或子目录。"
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

      <p v-if="loadError" class="form-error" role="alert">{{ loadError }}</p>
      <p v-else-if="loading" class="mobile-action-note">正在载入子目录…</p>
      <div v-else class="move-sheet-list" role="list">
        <button
          v-for="item in containers"
          :key="item.id"
          type="button"
          class="mobile-action move-sheet-item"
          :disabled="!movingNode || isInvalidMoveTarget(movingNode, item)"
          @click="enterContainer(item)"
        >
          <span class="move-sheet-icon" aria-hidden="true">{{ item.kind === 0 ? '▤' : 'M' }}</span>
          <span class="move-sheet-name">{{ item.name }}</span>
          <span v-if="movingNode && isInvalidMoveTarget(movingNode, item)" class="move-sheet-badge">
            {{ item.id === movingNode.id ? '当前项目' : '子目录' }}
          </span>
          <span v-else-if="movingNode?.parentId === item.id" class="move-sheet-badge">当前位置</span>
          <span v-else class="move-sheet-chevron" aria-hidden="true">›</span>
        </button>
        <p v-if="!containers.length" class="mobile-action-note">该目录下没有可选的子文件夹或父页面。</p>
      </div>

      <div class="move-sheet-footer">
        <button
          type="button"
          class="primary-button wide move-sheet-confirm"
          :disabled="!canConfirmMove"
          @click="confirmMove"
        >
          {{
            movingNode?.parentId === currentTarget.id
              ? `当前已位于「${trail.length <= 1 ? '根目录' : currentTarget.name}」`
              : `移动到「${trail.length <= 1 ? '根目录' : currentTarget.name}」`
          }}
        </button>
      </div>
    </div>
  </BottomSheet>
</template>

<style scoped>
.move-sheet {
  display: grid;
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
  border-radius: 999px;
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
  gap: 8px;
}
.move-sheet-item {
  min-height: var(--tap-primary, 48px);
}
.move-sheet-icon {
  flex: none;
  font-size: 14px;
  color: var(--accent, #0b6b5f);
}
.move-sheet-name {
  flex: 1;
  min-width: 0;
  overflow-wrap: anywhere;
}
.move-sheet-badge {
  flex: none;
  font-size: 12px;
  color: var(--muted, #6b7280);
  padding: 2px 8px;
  border-radius: 999px;
  background: #f3f5f6;
}
.move-sheet-chevron {
  flex: none;
  font-size: 18px;
  color: var(--muted, #6b7280);
}
.move-sheet-footer {
  position: sticky;
  bottom: 0;
  padding-top: 8px;
  background: #fff;
  border-top: 1px solid var(--line);
}
.move-sheet-confirm {
  min-height: var(--tap-primary, 48px);
  font-size: 15px;
}
</style>
