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

export function moveTabFocus<T extends string>(
  event: KeyboardEvent,
  keys: readonly T[],
  current: T,
  onSelect: (next: T) => void,
) {
  const index = keys.indexOf(current)
  if (index < 0 || !keys.length) return
  let nextIndex: number
  if (event.key === 'ArrowRight') nextIndex = (index + 1) % keys.length
  else if (event.key === 'ArrowLeft') nextIndex = (index - 1 + keys.length) % keys.length
  else if (event.key === 'Home') nextIndex = 0
  else if (event.key === 'End') nextIndex = keys.length - 1
  else return
  event.preventDefault()
  const next = keys[nextIndex]!
  onSelect(next)
  const list = event.currentTarget as HTMLElement | null
  void nextTick(() => list?.querySelectorAll<HTMLButtonElement>('[role="tab"]')[nextIndex]?.focus())
}
