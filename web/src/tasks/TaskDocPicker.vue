<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue'
import { api, buildSearchQuery, type SearchHit, type SearchResponse, type Workspace } from '../api'
import { isAbortError, splitHighlightSegments } from '../shared/searchHighlight'
import { requestOptions, search, taskError, type SourceDoc } from './tasksApi'

const props = defineProps<{ projectId: string }>()
const emit = defineEmits<{ pick: [source: SourceDoc] }>()

type Node = {
  id: string
  name: string
  kind: number
  hasChildren: boolean
  currentRevisionId: string | null
}

const SEARCH_DEBOUNCE_MS = 200

const libraries = ref<Workspace[]>([])
const recommended = ref<string[]>([])
const workspace = ref('')
const trail = ref<{ id: string; name: string }[]>([])
const nodes = ref<Node[]>([])
const busy = ref(false)
const error = ref('')

const docQuery = ref('')
const searchHits = ref<SearchHit[]>([])
const searchBusy = ref(false)
const searchError = ref('')
const searchRan = ref(false)

let setupSeq = 0
let treeSeq = 0
let searchSeq = 0
let searchTimer: ReturnType<typeof setTimeout> | null = null
let searchController: AbortController | null = null

const isSearching = computed(() => Boolean(docQuery.value.trim()))
const parent = computed(() => trail.value.at(-1)?.id)

function cancelDocSearch() {
  if (searchTimer !== null) {
    clearTimeout(searchTimer)
    searchTimer = null
  }
  searchController?.abort()
  searchController = null
  searchSeq += 1
  searchBusy.value = false
}

function clearDocSearch() {
  docQuery.value = ''
  cancelDocSearch()
  searchHits.value = []
  searchError.value = ''
  searchRan.value = false
}

async function runDocSearch() {
  if (searchTimer !== null) {
    clearTimeout(searchTimer)
    searchTimer = null
  }
  const q = docQuery.value.trim()
  const wsId = workspace.value
  if (!q || !wsId) {
    cancelDocSearch()
    searchHits.value = []
    searchError.value = ''
    searchRan.value = false
    return
  }

  searchController?.abort()
  const controller = new AbortController()
  searchController = controller
  const seq = ++searchSeq
  searchBusy.value = true
  searchError.value = ''

  try {
    const qs = buildSearchQuery({
      q,
      type: 'document',
      workspaceId: wsId,
      limit: 20,
      includeSnippets: true,
    })
    const res = await api<SearchResponse>(`/v1/search?${qs.toString()}`, {
      ...requestOptions,
      signal: controller.signal,
    })
    if (seq !== searchSeq || controller.signal.aborted) return
    searchHits.value = (res.results ?? []).filter(hit => Boolean(hit.fileNodeId) && (!hit.workspaceId || hit.workspaceId === wsId))
    searchRan.value = true
  } catch (cause) {
    if (seq !== searchSeq || controller.signal.aborted || isAbortError(cause)) return
    searchHits.value = []
    searchRan.value = false
    searchError.value = taskError(cause)
  } finally {
    if (seq === searchSeq) {
      searchBusy.value = false
      if (searchController === controller) {
        searchController = null
      }
    }
  }
}

function scheduleDocSearch() {
  cancelDocSearch()
  searchHits.value = []
  searchError.value = ''
  searchRan.value = false
  const q = docQuery.value.trim()
  if (!q) return
  searchTimer = setTimeout(() => {
    searchTimer = null
    void runDocSearch()
  }, SEARCH_DEBOUNCE_MS)
}

function pickSearchHit(hit: SearchHit) {
  if (!hit.fileNodeId) return
  emit('pick', {
    workspaceId: hit.workspaceId ?? workspace.value,
    nodeId: hit.fileNodeId,
    name: hit.name,
  })
}

watch(
  () => props.projectId,
  async project => {
    const seq = ++setupSeq
    treeSeq++
    clearDocSearch()
    libraries.value = []
    recommended.value = []
    workspace.value = ''
    trail.value = []
    nodes.value = []
    error.value = ''
    if (!project) return
    try {
      const [all, detail] = await Promise.all([
        api<{ workspaces: Workspace[] }>('/v1/workspaces', requestOptions),
        api<{ effectiveWorkspaces: { id: string | null; accessible: boolean }[] }>(
          '/v1/projects/' + project,
          requestOptions,
        ),
      ])
      if (seq !== setupSeq) return
      recommended.value = detail.effectiveWorkspaces.filter(w => w.accessible && w.id).map(w => w.id!)
      libraries.value = [...all.workspaces].sort(
        (a, b) =>
          Number(recommended.value.includes(b.id)) - Number(recommended.value.includes(a.id))
          || a.name.localeCompare(b.name),
      )
      workspace.value = libraries.value[0]?.id ?? ''
    } catch (e) {
      if (seq === setupSeq) error.value = taskError(e)
    }
  },
  { immediate: true },
)

watch(
  () => [workspace.value, parent.value],
  async () => {
    const seq = ++treeSeq
    nodes.value = []
    busy.value = false
    if (!workspace.value) return
    error.value = ''
    busy.value = true
    try {
      const data = await api<{ nodes: Node[] }>(
        '/v1/workspaces/' + workspace.value + '/files/tree' + search({ parentId: parent.value }),
        requestOptions,
      )
      if (seq === treeSeq) nodes.value = data.nodes
    } catch (e) {
      if (seq === treeSeq) error.value = taskError(e)
    } finally {
      if (seq === treeSeq) busy.value = false
    }
  },
  { immediate: true },
)

watch(workspace, () => {
  if (docQuery.value.trim()) {
    void runDocSearch()
  } else {
    cancelDocSearch()
  }
})

watch(docQuery, () => {
  scheduleDocSearch()
})

onUnmounted(() => {
  cancelDocSearch()
})
</script>

<template>
  <div class="picker">
    <label>
      知识库
      <select v-model="workspace" @change="trail = []">
        <option v-for="w in libraries" :key="w.id" :value="w.id">
          {{ w.name }}{{ recommended.includes(w.id) ? ' · 项目关联' : '' }}
        </option>
      </select>
    </label>

    <div class="picker-search-row">
      <input
        v-model="docQuery"
        type="search"
        maxlength="100"
        class="picker-search-input"
        aria-label="搜索知识库文档"
        placeholder="搜索当前空间文档名称或正文…"
        :disabled="!workspace"
        @keydown.enter.prevent="runDocSearch()"
      />
      <button
        v-if="docQuery"
        type="button"
        class="text-button picker-search-clear"
        @click="clearDocSearch"
      >
        清除
      </button>
    </div>

    <template v-if="isSearching">
      <p v-if="searchError" role="alert">{{ searchError }}</p>
      <p v-else-if="searchBusy" role="status">正在搜索文档…</p>
      <p v-else-if="searchRan && !searchHits.length">没有找到匹配的文档</p>
      <ul v-else-if="searchHits.length" class="picker-search-results">
        <li v-for="hit in searchHits" :key="hit.fileNodeId ?? hit.name" class="picker-search-item">
          <div class="picker-hit-copy">
            <strong class="picker-hit-title">
              <template v-for="(seg, idx) in splitHighlightSegments(hit.name, hit.highlightTerms)" :key="idx">
                <mark v-if="seg.match" class="picker-mark">{{ seg.text }}</mark>
                <template v-else>{{ seg.text }}</template>
              </template>
            </strong>
            <span v-if="hit.path" class="picker-hit-path">{{ hit.path }}</span>
            <small v-if="hit.snippet" class="picker-hit-snippet">
              <template v-for="(seg, idx) in splitHighlightSegments(hit.snippet, hit.highlightTerms)" :key="idx">
                <mark v-if="seg.match" class="picker-mark">{{ seg.text }}</mark>
                <template v-else>{{ seg.text }}</template>
              </template>
            </small>
          </div>
          <button type="button" class="text-button" @click="pickSearchHit(hit)">关联</button>
        </li>
      </ul>
    </template>

    <template v-else>
      <div v-if="trail.length" class="crumb">
        <button type="button" class="text-button" @click="trail = trail.slice(0, -1)">上一级</button>
        <span>{{ trail.map(n => n.name).join(' / ') }}</span>
      </div>
      <p v-if="error" role="alert">{{ error }}</p>
      <p v-else-if="busy">正在读取目录…</p>
      <p v-else-if="!nodes.length">没有可选文件</p>
      <ul v-else>
        <li v-for="n in nodes" :key="n.id">
          <span>{{ n.name }}</span>
          <button
            v-if="n.hasChildren || n.kind === 0"
            type="button"
            class="text-button"
            @click="trail = [...trail, { id: n.id, name: n.name }]"
          >
            展开
          </button>
          <button
            v-if="n.kind !== 0 && n.currentRevisionId"
            type="button"
            class="text-button"
            @click="emit('pick', { workspaceId: workspace, nodeId: n.id, name: n.name })"
          >
            关联
          </button>
        </li>
      </ul>
    </template>
  </div>
</template>

<style scoped>
.picker {
  display: grid;
  gap: 8px;
}
label {
  display: grid;
  gap: 4px;
}
.picker-search-row {
  display: flex;
  align-items: center;
  gap: 6px;
}
.picker-search-input {
  flex: 1;
  min-width: 0;
  min-height: var(--control-height, 34px);
}
.picker-search-clear {
  flex: none;
  white-space: nowrap;
}
ul {
  padding: 0;
  list-style: none;
  max-height: 220px;
  overflow: auto;
  margin: 0;
}
.crumb,
li {
  display: flex;
  align-items: center;
  gap: 8px;
}
li {
  border-bottom: 1px solid var(--line);
  padding: 6px 4px;
}
li > span {
  flex: 1;
  overflow-wrap: anywhere;
}
.picker-search-item {
  align-items: flex-start;
}
.picker-hit-copy {
  flex: 1;
  min-width: 0;
  display: grid;
  gap: 2px;
}
.picker-hit-title {
  font-size: 13px;
  font-weight: 600;
  overflow-wrap: anywhere;
}
.picker-hit-path {
  color: var(--muted);
  font-size: 11.5px;
  overflow-wrap: anywhere;
}
.picker-hit-snippet {
  color: var(--ink-2);
  font-size: 12px;
  line-height: 1.45;
  overflow-wrap: anywhere;
}
.picker-mark {
  background: #fef08a;
  color: var(--ink);
  padding: 0 2px;
  border-radius: 3px;
}
[role='alert'] {
  color: var(--danger);
}
</style>
