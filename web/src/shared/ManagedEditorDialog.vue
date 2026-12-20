<script setup lang="ts">
import './admin-console.css'
import { computed, nextTick, ref, useId } from 'vue'
import { ElDialog } from 'element-plus'
import { layoutState } from '../mobile/layout'

const props = defineProps<{
  title: string
  formLabel?: string
  busy: boolean
  error?: string
  submitLabel?: string
  submitDisabled?: boolean
  closeWhileBusy?: boolean
  tabs?: readonly { id: string; label: string }[]
}>()
const emit = defineEmits<{ submit: []; close: [] }>()
const formId = useId()
const compact = computed(() => layoutState.level === 'compact')
const active = ref(props.tabs?.[0]?.id ?? '')
const tabList = ref<HTMLElement>()
const attempted = ref(false)
const editorForm = ref<HTMLFormElement>()
const fieldError = ref<{ field: string; tab: string; message: string }>()
const fieldErrorId = useId()

function findField(field: string) {
  return Array.from(editorForm.value?.querySelectorAll<HTMLElement>('[data-field]') ?? [])
    .find(candidate => candidate.dataset.field === field)
}

function focusableControl(control: HTMLElement) {
  return control.matches('input, select, textarea, button, [tabindex]')
    ? control
    : control.querySelector<HTMLElement>('[role="combobox"], input, select, textarea, button')
}

async function showFieldError(field: string, message: string) {
  const control = findField(field)
  const tab = control?.closest<HTMLElement>('[data-managed-tab]')?.dataset.managedTab
  if (!control || (props.tabs && !tab)) return false
  clearFieldError()
  if (tab) active.value = tab
  fieldError.value = { field, tab: tab ?? '', message }
  await nextTick()
  const target = focusableControl(control) ?? control
  target.setAttribute('aria-invalid', 'true')
  target.setAttribute('aria-errormessage', fieldErrorId)
  target.focus()
  return true
}

function clearFieldError() {
  if (!fieldError.value) return
  const control = findField(fieldError.value.field)
  const target = control ? focusableControl(control) ?? control : undefined
  target?.removeAttribute('aria-invalid')
  target?.removeAttribute('aria-errormessage')
  fieldError.value = undefined
}

defineExpose({ showFieldError })

function tabKeydown(event: KeyboardEvent, index: number) {
  const tabs = props.tabs ?? []
  const shift = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0
  const target = event.key === 'Home' ? tabs[0] : event.key === 'End' ? tabs.at(-1)
    : shift ? tabs[(index + shift + tabs.length) % tabs.length] : undefined
  if (!target) return
  event.preventDefault()
  active.value = target.id
  tabList.value?.querySelector<HTMLButtonElement>(`#${formId}-tab-${target.id}`)?.focus()
}

async function submit(event: SubmitEvent) {
  if (props.busy || props.submitDisabled) return
  attempted.value = true
  clearFieldError()
  const form = event.currentTarget as HTMLFormElement
  const invalid = Array.from(form.querySelectorAll<HTMLElement>('input, select, textarea, [data-managed-invalid]'))
    .find(field => isFormControl(field) ? field.willValidate && !field.validity.valid : true)
  if (!invalid) {
    emit('submit')
    return
  }
  const panel = invalid.closest<HTMLElement>('[data-managed-tab]')
  if (panel?.dataset.managedTab) active.value = panel.dataset.managedTab
  await nextTick()
  if (isFormControl(invalid)) {
    invalid.reportValidity()
    invalid.focus()
  } else focusableControl(invalid)?.focus()
}

function isFormControl(field: HTMLElement): field is HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement {
  return field instanceof HTMLInputElement || field instanceof HTMLSelectElement || field instanceof HTMLTextAreaElement
}

function close() {
  if (!props.busy || props.closeWhileBusy) emit('close')
}
</script>

<template>
  <ElDialog :model-value="true" :title="title" :width="tabs ? undefined : 'min(calc(100vw - 32px), 760px)'" append-to-body
    :fullscreen="compact" :align-center="!compact"
    :class="[compact ? 'mobile-fullscreen-dialog' : tabs ? 'app-fixed-dialog' : 'app-scroll-dialog', { 'managed-tabbed-dialog': tabs }]"
    :close-on-click-modal="false" :close-on-press-escape="!busy || closeWhileBusy" :show-close="!busy || closeWhileBusy"
    @update:model-value="value => { if (!value) close() }">
    <form ref="editorForm" :id="formId" :aria-label="formLabel" :class="[tabs ? 'dialog-shell-layout' : 'console-controls', { 'managed-validation-attempted': attempted }]"
      novalidate @input="clearFieldError" @submit.prevent="submit">
      <slot name="notice" />
      <template v-if="tabs">
        <div ref="tabList" class="site-dialog-tabs" role="tablist" :aria-label="formLabel ?? '配置'">
          <button v-for="(tab, index) in tabs" :id="`${formId}-tab-${tab.id}`" :key="tab.id" type="button" role="tab"
            :class="{ active: active === tab.id }" :aria-selected="active === tab.id" :tabindex="active === tab.id ? 0 : -1"
            :aria-controls="`${formId}-panel-${tab.id}`" @click="active = tab.id" @keydown="tabKeydown($event, index)">{{ tab.label }}</button>
        </div>
        <div v-for="tab in tabs" v-show="active === tab.id" :id="`${formId}-panel-${tab.id}`" :key="tab.id"
          class="dialog-tab-scroll managed-tab-panel" role="tabpanel" :aria-labelledby="`${formId}-tab-${tab.id}`" :data-managed-tab="tab.id">
          <p v-if="fieldError?.tab === tab.id" :id="fieldErrorId" class="form-error" role="alert">{{ fieldError.message }}</p>
          <div class="console-controls"><slot :name="tab.id" /></div>
        </div>
      </template>
      <template v-else>
        <p v-if="fieldError" :id="fieldErrorId" class="form-error" role="alert">{{ fieldError.message }}</p>
        <p v-if="error" class="form-error" role="alert">{{ error }}</p>
        <slot />
      </template>
    </form>
    <template #footer>
      <p v-if="tabs && error" class="form-error managed-dialog-error" role="alert">{{ error }}</p>
      <div class="dialog-actions managed-dialog-actions">
        <slot name="leading-actions" />
        <button type="button" class="secondary-button" :disabled="busy && !closeWhileBusy" @click="close">取消</button>
        <button type="submit" class="primary-button" :form="formId" :disabled="busy || submitDisabled">
          {{ submitLabel ?? (busy ? '正在保存…' : '保存') }}
        </button>
      </div>
    </template>
  </ElDialog>
</template>

<style scoped>
.managed-dialog-actions { margin-top: 0; }
.managed-dialog-error { margin: 0 0 8px; text-align: start; }
:global([data-layout='compact'] .mobile-fullscreen-dialog.managed-tabbed-dialog > .el-dialog__body) {
  display: flex;
  flex-direction: column;
  overflow: hidden;
  padding: 0;
}
html[data-layout='compact'] .managed-tabbed-dialog .managed-tab-panel {
  overflow-y: auto;
  padding: 12px max(16px, var(--safe-right)) 16px max(16px, var(--safe-left));
}
html[data-layout='compact'] .managed-tabbed-dialog .site-dialog-tabs {
  padding-inline: max(16px, var(--safe-left)) max(16px, var(--safe-right));
}
</style>
