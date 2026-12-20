import { nextTick, type Ref } from 'vue'

export class FormFieldError extends Error {
  constructor(readonly field: string, message: string) {
    super(message)
  }
}

export function fieldName(field: string) {
  return field.replace(/^fields\./i, '').split(/[.\[]/, 1)[0]?.toLowerCase()
}

export async function focusFormControl<T extends string>(control: HTMLElement, tab: Ref<T>) {
  const panel = control.closest<HTMLElement>('[data-form-tab]')?.dataset.formTab
  if (panel) tab.value = panel as T
  await nextTick()
  const target = control.matches('input, select, textarea, button, [tabindex]')
    ? control
    : control.querySelector<HTMLElement>('[contenteditable="true"]')
      ?? control.querySelector<HTMLElement>('input, select, textarea, button')
  target?.focus()
}

export function formField(form: HTMLElement | undefined, name: string) {
  return Array.from(form?.querySelectorAll<HTMLElement>('[data-field], [name]') ?? [])
    .find(control => (control.dataset.field ?? control.getAttribute('name'))?.toLowerCase() === fieldName(name))
}
