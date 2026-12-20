<script setup lang="ts">
import { ref, watch } from 'vue'
import AnalyticsCatalogView from './AnalyticsCatalogView.vue'
import AnalyticsDefinitionView from './AnalyticsDefinitionView.vue'
import AnalyticsTemplateRunView from './AnalyticsTemplateRunView.vue'
import type { Card, DefinitionKind, Spec } from './analyticsApi'

type CatalogTab = 'overview' | DefinitionKind | 'templates'

const props = defineProps<{
  scope: string
  writable: boolean
  permissionRevision?: number
  kind?: DefinitionKind
  definitionId?: string
}>()

const emit = defineEmits<{ navigate: [kind?: DefinitionKind, id?: string]; 'permission-error': [] }>()

const creating = ref<DefinitionKind>()
const draftSeed = ref<{ name: string; spec?: Spec; cards?: Card[] }>()
const activeTemplate = ref<{ kind: DefinitionKind; templateKey: string }>()
const catalogTab = ref<CatalogTab>(props.kind ?? 'overview')

watch(
  () => [props.scope, props.kind, props.definitionId],
  () => {
    creating.value = undefined
    draftSeed.value = undefined
    activeTemplate.value = undefined
    if (props.kind) catalogTab.value = props.kind
  },
)

function navigate(kind?: DefinitionKind, id?: string) {
  creating.value = undefined
  draftSeed.value = undefined
  activeTemplate.value = undefined
  if (kind) catalogTab.value = kind
  emit('navigate', kind, id)
}

function startCreate(kind: DefinitionKind, seed?: { name: string; spec?: Spec; cards?: Card[] }) {
  activeTemplate.value = undefined
  draftSeed.value = seed
  creating.value = kind
}

function openTemplate(kind: DefinitionKind, templateKey: string) {
  creating.value = undefined
  draftSeed.value = undefined
  catalogTab.value = 'templates'
  activeTemplate.value = { kind, templateKey }
}

function backToTemplates() {
  activeTemplate.value = undefined
  catalogTab.value = 'templates'
}
</script>

<template>
  <div class="analytics">
    <AnalyticsTemplateRunView
      v-if="activeTemplate"
      :key="[scope, activeTemplate.kind, activeTemplate.templateKey].join('/')"
      :scope="scope"
      :kind="activeTemplate.kind"
      :template-key="activeTemplate.templateKey"
      :writable="writable"
      :permission-revision="permissionRevision"
      @back="backToTemplates"
      @created="(k, id) => navigate(k, id)"
      @customize="(k, seed) => startCreate(k, seed)"
      @permission-error="emit('permission-error')"
    />
    <AnalyticsDefinitionView
      v-else-if="creating || (kind && definitionId)"
      :key="[scope, kind, definitionId, creating, draftSeed?.name ?? ''].join('/')"
      :scope="scope"
      :kind="creating ?? kind!"
      :id="definitionId"
      :initial-draft="draftSeed"
      :writable="writable"
      :permission-revision="permissionRevision"
      @navigate="navigate"
      @permission-error="emit('permission-error')"
    />
    <AnalyticsCatalogView
      v-else
      :key="scope"
      :scope="scope"
      :kind="kind"
      :initial-tab="catalogTab"
      :writable="writable"
      :permission-revision="permissionRevision"
      @navigate="navigate"
      @create="startCreate"
      @open-template="openTemplate"
      @permission-error="emit('permission-error')"
    />
  </div>
</template>

<style scoped>
.analytics {
  min-width: 0;
  display: grid;
  align-content: start;
  gap: 12px;
  color: var(--ink);
}
</style>
