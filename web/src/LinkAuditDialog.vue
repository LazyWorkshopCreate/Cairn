<script setup lang="ts">
import { computed, ref } from 'vue'
import { ElDialog } from 'element-plus'
import { api, type FileNode } from './api'
import { errorText } from './desktop/errors'
import { layoutState } from './mobile/layout'
import { moveTabFocus } from './shared/formValidation'
import UiIcon from './shared/UiIcon.vue'

interface UnreadableNode {
  nodeId: string
  path: string
  reason: string
}

interface BrokenLink {
  sourceNodeId: string
  sourcePath: string
  linkKind: string
  rawTarget: string
  resolvedPath: string | null
  reason: string
}

interface ValidLink {
  sourceNodeId: string
  sourcePath: string
  linkKind: string
  rawTarget: string
  targetWorkspaceId: string
  targetNodeId: string
  targetPath: string
}

interface BacklinkSource {
  sourceNodeId: string
  sourcePath: string
}

interface BacklinkItem {
  targetNodeId: string
  targetPath: string
  incomingCount: number
  sources: BacklinkSource[]
}

interface LinkAuditResponse {
  workspaceId: string
  scope: 'workspace' | 'subtree' | 'node'
  rootNodeId: string | null
  scannedDocuments: number
  totalLinksChecked: number
  validLinkCount: number
  brokenLinkCount: number
  truncated: boolean
  unreadableNodes: UnreadableNode[]
  brokenLinks: BrokenLink[]
  validLinks: ValidLink[]
  backlinks: BacklinkItem[]
}

type AuditTab = 'broken' | 'backlinks' | 'valid' | 'unreadable'

const reasonLabels: Record<string, string> = {
  target_not_found: '目标不存在',
  target_deleted: '目标已删除',
  kind_mismatch: '类型不匹配',
  path_escapes_root: '越出根目录',
  invalid_path: '路径非法',
  blob_missing: '正文缺失',
}

const emit = defineEmits<{
  'open-node': [target: { workspaceId: string; nodeId: string }]
}>()

const open = ref(false)
const workspaceId = ref('')
const workspaceName = ref('')
const currentNode = ref<FileNode | null>(null)
const scope = ref<'workspace' | 'node'>('workspace')
const includeValid = ref(true)
const loading = ref(false)
const error = ref('')
const result = ref<LinkAuditResponse | null>(null)
const activeTab = ref<AuditTab>('broken')
let requestSeq = 0

const canAuditNode = computed(() =>
  Boolean(currentNode.value && (currentNode.value.kind === 1 || currentNode.value.kind === 2)),
)

const tabList = computed<{ key: AuditTab; label: string; count: number }[]>(() => {
  const data = result.value
  const items: { key: AuditTab; label: string; count: number }[] = [
    { key: 'broken', label: '断链', count: data?.brokenLinkCount ?? 0 },
    { key: 'backlinks', label: '反向链接', count: data?.backlinks.length ?? 0 },
    { key: 'valid', label: '有效链接', count: data?.validLinkCount ?? 0 },
  ]
  if (data && data.unreadableNodes.length > 0) {
    items.push({ key: 'unreadable', label: '异常文档', count: data.unreadableNodes.length })
  }
  return items
})

const tabKeys = computed(() => tabList.value.map(item => item.key))

const dialogTitle = computed(() =>
  workspaceName.value ? `链接审计 · ${workspaceName.value}` : '链接审计',
)

function reasonText(reason: string): string {
  return reasonLabels[reason] ?? reason
}

async function runAudit() {
  if (!workspaceId.value) return
  const seq = ++requestSeq
  loading.value = true
  error.value = ''
  const params = new URLSearchParams()
  if (scope.value === 'node' && canAuditNode.value && currentNode.value) {
    params.set('nodeId', currentNode.value.id)
  }
  if (includeValid.value) {
    params.set('includeValid', 'true')
  }
  params.set('limit', '200')
  try {
    const data = await api<LinkAuditResponse>(
      `/v1/workspaces/${workspaceId.value}/files/link-audit?${params.toString()}`,
    )
    if (seq !== requestSeq) return
    result.value = data
    if (activeTab.value === 'unreadable' && data.unreadableNodes.length === 0) {
      activeTab.value = 'broken'
    }
  } catch (cause) {
    if (seq !== requestSeq) return
    result.value = null
    error.value = errorText(cause)
  } finally {
    if (seq === requestSeq) loading.value = false
  }
}

async function show(targetWorkspaceId: string, name = '', node: FileNode | null = null) {
  workspaceId.value = targetWorkspaceId
  workspaceName.value = name
  currentNode.value = node
  scope.value = 'workspace'
  includeValid.value = true
  activeTab.value = 'broken'
  result.value = null
  error.value = ''
  open.value = true
  await runAudit()
}

function setScope(next: 'workspace' | 'node') {
  if (scope.value === next) return
  scope.value = next
  void runAudit()
}

function onIncludeValidChange() {
  void runAudit()
}

function openNode(targetWorkspaceId: string, nodeId: string) {
  open.value = false
  emit('open-node', { workspaceId: targetWorkspaceId, nodeId })
}

defineExpose({ show })
</script>

<template>
  <ElDialog
    v-model="open"
    :title="dialogTitle"
    width="min(94vw, 760px)"
    :fullscreen="layoutState.level === 'compact'"
    :align-center="layoutState.level !== 'compact'"
    :class="layoutState.level === 'compact' ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'"
    append-to-body
    destroy-on-close
  >
    <div class="link-audit-dialog">
      <div class="audit-controls">
        <div class="audit-scope-group" role="group" aria-label="审计范围">
          <button
            type="button"
            class="secondary-button audit-scope-btn"
            :class="{ active: scope === 'workspace' }"
            :aria-pressed="scope === 'workspace'"
            :disabled="loading"
            data-testid="audit-scope-workspace"
            @click="setScope('workspace')"
          >
            整个知识库
          </button>
          <button
            v-if="canAuditNode"
            type="button"
            class="secondary-button audit-scope-btn"
            :class="{ active: scope === 'node' }"
            :aria-pressed="scope === 'node'"
            :disabled="loading"
            data-testid="audit-scope-node"
            @click="setScope('node')"
          >
            当前文档
          </button>
        </div>
        <label class="audit-check">
          <input
            v-model="includeValid"
            type="checkbox"
            :disabled="loading"
            data-testid="audit-include-valid"
            @change="onIncludeValidChange"
          />
          <span>包含有效链接与反链</span>
        </label>
        <button
          type="button"
          class="secondary-button audit-refresh-btn"
          :disabled="loading"
          data-testid="audit-refresh"
          @click="runAudit"
        >
          <UiIcon name="reload" :size="15" />
          重新扫描
        </button>
      </div>

      <p v-if="loading" class="form-hint" role="status">正在扫描知识库链接…</p>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>

      <template v-if="result && !loading">
        <div class="audit-kpis" aria-label="链接审计统计">
          <div class="audit-kpi">
            <span>已扫描文档</span>
            <strong>{{ result.scannedDocuments }}</strong>
          </div>
          <div class="audit-kpi" :class="{ 'is-danger': result.brokenLinkCount > 0 }">
            <span>断链</span>
            <strong>{{ result.brokenLinkCount }}</strong>
          </div>
          <div class="audit-kpi">
            <span>有效链接</span>
            <strong>{{ result.validLinkCount }}</strong>
          </div>
          <div class="audit-kpi" :class="{ 'is-warning': result.unreadableNodes.length > 0 }">
            <span>异常文档</span>
            <strong>{{ result.unreadableNodes.length }}</strong>
          </div>
        </div>

        <p v-if="result.truncated" class="audit-notice" role="status" data-testid="audit-truncated">
          <UiIcon name="info" :size="15" />
          <span>结果已达单次展示上限（200 条），可切换至「当前文档」或使用 <code>cairn link-audit</code> 调整 <code>--limit</code>。</span>
        </p>

        <div
          class="site-dialog-tabs"
          role="tablist"
          aria-label="链接审计结果"
          @keydown="moveTabFocus($event, tabKeys, activeTab, next => { activeTab = next })"
        >
          <button
            v-for="tab in tabList"
            :key="tab.key"
            type="button"
            role="tab"
            :tabindex="activeTab === tab.key ? 0 : -1"
            :aria-selected="activeTab === tab.key"
            :class="{ active: activeTab === tab.key }"
            :data-testid="`audit-tab-${tab.key}`"
            @click="activeTab = tab.key"
          >
            {{ tab.label }}（{{ tab.count }}）
          </button>
        </div>

        <div v-if="activeTab === 'broken'" role="tabpanel" class="audit-panel">
          <p v-if="result.brokenLinks.length === 0" class="audit-empty">未发现断链。</p>
          <ul v-else class="audit-list">
            <li v-for="(item, idx) in result.brokenLinks" :key="`${item.sourceNodeId}-${item.rawTarget}-${idx}`" class="audit-item">
              <div class="audit-item-main">
                <button
                  type="button"
                  class="text-button audit-node-link"
                  @click="openNode(result.workspaceId, item.sourceNodeId)"
                >
                  {{ item.sourcePath }}
                </button>
                <span class="audit-arrow" aria-hidden="true">→</span>
                <code class="audit-target">{{ item.rawTarget }}</code>
              </div>
              <div class="audit-item-meta">
                <span class="audit-badge is-danger">{{ reasonText(item.reason) }}</span>
                <span class="audit-kind">{{ item.linkKind === 'media' ? '媒体' : '链接' }}</span>
              </div>
            </li>
          </ul>
        </div>

        <div v-else-if="activeTab === 'backlinks'" role="tabpanel" class="audit-panel">
          <p v-if="!includeValid" class="audit-empty">勾选「包含有效链接与反链」后显示反向链接。</p>
          <p v-else-if="result.backlinks.length === 0" class="audit-empty">暂无反向链接。</p>
          <ul v-else class="audit-list">
            <li v-for="item in result.backlinks" :key="item.targetNodeId" class="audit-item is-stacked">
              <div class="audit-item-main">
                <button
                  type="button"
                  class="text-button audit-node-link"
                  @click="openNode(result.workspaceId, item.targetNodeId)"
                >
                  {{ item.targetPath }}
                </button>
                <span class="audit-badge">被引用 {{ item.incomingCount }} 次</span>
              </div>
              <div class="audit-sources">
                <button
                  v-for="src in item.sources"
                  :key="src.sourceNodeId"
                  type="button"
                  class="audit-source-chip"
                  @click="openNode(result.workspaceId, src.sourceNodeId)"
                >
                  {{ src.sourcePath }}
                </button>
              </div>
            </li>
          </ul>
        </div>

        <div v-else-if="activeTab === 'valid'" role="tabpanel" class="audit-panel">
          <p v-if="!includeValid" class="audit-empty">勾选「包含有效链接与反链」后显示有效链接明细。</p>
          <p v-else-if="result.validLinks.length === 0" class="audit-empty">暂无有效内部链接。</p>
          <ul v-else class="audit-list">
            <li v-for="(item, idx) in result.validLinks" :key="`${item.sourceNodeId}-${item.targetNodeId}-${idx}`" class="audit-item">
              <div class="audit-item-main">
                <button
                  type="button"
                  class="text-button audit-node-link"
                  @click="openNode(result.workspaceId, item.sourceNodeId)"
                >
                  {{ item.sourcePath }}
                </button>
                <span class="audit-arrow" aria-hidden="true">→</span>
                <button
                  type="button"
                  class="text-button audit-node-link"
                  @click="openNode(item.targetWorkspaceId, item.targetNodeId)"
                >
                  {{ item.targetPath }}
                </button>
              </div>
              <div class="audit-item-meta">
                <span class="audit-kind">{{ item.linkKind === 'media' ? '媒体' : '链接' }}</span>
              </div>
            </li>
          </ul>
        </div>

        <div v-else-if="activeTab === 'unreadable'" role="tabpanel" class="audit-panel">
          <ul class="audit-list">
            <li v-for="item in result.unreadableNodes" :key="item.nodeId" class="audit-item">
              <div class="audit-item-main">
                <button
                  type="button"
                  class="text-button audit-node-link"
                  @click="openNode(result.workspaceId, item.nodeId)"
                >
                  {{ item.path }}
                </button>
              </div>
              <div class="audit-item-meta">
                <span class="audit-badge is-warning">{{ reasonText(item.reason) }}</span>
              </div>
            </li>
          </ul>
        </div>
      </template>
    </div>
  </ElDialog>
</template>

<style scoped>
.link-audit-dialog {
  display: grid;
  gap: 12px;
  min-width: 0;
}
.audit-controls {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 12px;
}
.audit-scope-group {
  display: inline-flex;
  gap: 6px;
}
.audit-scope-btn.active {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
}
.audit-check {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  margin: 0;
  font-weight: 500;
  color: var(--ink-2);
  font-size: 13px;
  cursor: pointer;
}
.audit-refresh-btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  margin-left: auto;
}
.audit-kpis {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 8px;
}
.audit-kpi {
  display: grid;
  gap: 2px;
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--canvas);
}
.audit-kpi span {
  font-size: 12px;
  color: var(--muted);
}
.audit-kpi strong {
  font-size: 18px;
  line-height: 1.2;
  color: var(--ink);
  font-variant-numeric: tabular-nums;
}
.audit-kpi.is-danger strong {
  color: var(--danger);
}
.audit-kpi.is-warning strong {
  color: var(--warning-ink);
}
.audit-notice {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  margin: 0;
  padding: 8px 12px;
  border-radius: 6px;
  background: var(--warning-surface);
  color: var(--warning-ink);
  font-size: 12px;
  line-height: 1.5;
}
.audit-panel {
  min-height: 120px;
  max-height: 46dvh;
  overflow-y: auto;
}
.audit-empty {
  margin: 16px 0;
  text-align: center;
  color: var(--muted);
  font-size: 13px;
}
.audit-list {
  display: grid;
  gap: 8px;
  margin: 0;
  padding: 0;
  list-style: none;
}
.audit-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 6px 12px;
  padding: 8px 10px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--surface);
}
.audit-item.is-stacked {
  flex-direction: column;
  align-items: stretch;
}
.audit-item-main {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px 6px;
  min-width: 0;
}
.audit-node-link {
  min-height: 28px;
  padding: 2px 4px;
  font-size: 13px;
  font-weight: 500;
  text-align: left;
  overflow-wrap: anywhere;
}
.audit-arrow {
  color: var(--muted);
}
.audit-target {
  padding: 1px 6px;
  border-radius: 4px;
  background: var(--canvas);
  color: var(--ink-2);
  font-size: 12px;
  overflow-wrap: anywhere;
}
.audit-item-meta {
  display: flex;
  align-items: center;
  gap: 6px;
}
.audit-badge {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 999px;
  background: var(--canvas);
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}
.audit-badge.is-danger {
  background: var(--error-surface);
  color: var(--error-ink);
}
.audit-badge.is-warning {
  background: var(--warning-surface);
  color: var(--warning-ink);
}
.audit-kind {
  font-size: 12px;
  color: var(--muted);
}
.audit-sources {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.audit-source-chip {
  min-height: 26px;
  padding: 2px 8px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--canvas);
  color: var(--accent);
  font-size: 12px;
}
.audit-source-chip:hover {
  background: var(--accent-soft);
  border-color: var(--accent);
}
@media (max-width: 760px) {
  .audit-kpis {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
  .audit-refresh-btn {
    margin-left: 0;
  }
  .audit-node-link,
  .audit-source-chip {
    min-height: 44px;
  }
}
</style>
