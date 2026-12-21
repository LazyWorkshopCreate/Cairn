<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { Compartment, Extension, StateEffect } from '@codemirror/state'
import type { EditorView as CodeMirrorView } from '@codemirror/view'
import { layoutState } from './mobile/layout'

const props = withDefaults(defineProps<{
  modelValue: string
  language: 'markdown' | 'html'
  readonly: boolean
  label?: string
  lineWrapping?: boolean
  compact?: boolean
}>(), {
  lineWrapping: false,
  label: '文档源码',
  compact: false,
})

const emit = defineEmits<{ 'update:modelValue': [value: string]; scroll: [ratio: number] }>()
const host = ref<HTMLElement | null>(null)
const wrappingEnabled = computed(() => Boolean(props.lineWrapping || props.compact))

let view: CodeMirrorView | null = null
let resize: ResizeObserver | undefined
let EditorViewCtor: typeof import('codemirror').EditorView | null = null
let EditorStateCtor: typeof import('@codemirror/state').EditorState | null = null
let markdownExt: (() => Extension) | null = null
let htmlExt: (() => Extension) | null = null
let languageCompartment: Compartment | null = null
let readonlyCompartment: Compartment | null = null
let wrappingCompartment: Compartment | null = null
let themeCompartment: Compartment | null = null
let undoCommand: ((target: CodeMirrorView) => boolean) | null = null
let redoCommand: ((target: CodeMirrorView) => boolean) | null = null
let destroyed = false

function buildLanguageExtension(language: 'markdown' | 'html'): Extension {
  if (!markdownExt || !htmlExt) return []
  return language === 'markdown' ? markdownExt() : htmlExt()
}

function buildReadonlyExtension(readonly: boolean): Extension {
  if (!EditorStateCtor || !EditorViewCtor) return []
  return [
    EditorStateCtor.readOnly.of(readonly),
    EditorViewCtor.editable.of(!readonly),
    EditorViewCtor.contentAttributes.of({ 'aria-label': props.label }),
  ]
}

function buildThemeExtension(compact: boolean) {
  if (!EditorViewCtor || !compact) return []
  return EditorViewCtor.theme({
    '&': {
      fontSize: '16px',
    },
    '.cm-scroller': {
      lineHeight: '1.65',
      overflowX: 'hidden',
    },
    '.cm-content': {
      padding: '14px 12px',
      minHeight: '100%',
      overflowWrap: 'anywhere',
    },
    '.cm-gutters': {
      minHeight: '100%',
    },
  })
}

function reconfigureEditor() {
  if (
    !view
    || !EditorViewCtor
    || !languageCompartment
    || !readonlyCompartment
    || !wrappingCompartment
    || !themeCompartment
  ) {
    return
  }
  const effects: StateEffect<unknown>[] = [
    languageCompartment.reconfigure(buildLanguageExtension(props.language)),
    readonlyCompartment.reconfigure(buildReadonlyExtension(props.readonly)),
    wrappingCompartment.reconfigure(wrappingEnabled.value ? EditorViewCtor.lineWrapping : []),
    themeCompartment.reconfigure(buildThemeExtension(props.compact)),
  ]
  view.dispatch({ effects })
}

function onScroll() {
  const scroller = view?.scrollDOM
  if (!scroller) return
  const available = scroller.scrollHeight - scroller.clientHeight
  emit('scroll', available > 0 ? scroller.scrollTop / available : 0)
}

function getScrollRatio(): number {
  const scroller = view?.scrollDOM
  if (!scroller) return 0
  const available = scroller.scrollHeight - scroller.clientHeight
  return available > 0 ? Math.max(0, Math.min(1, scroller.scrollTop / available)) : 0
}

function scrollToRatio(ratio: number): boolean {
  const scroller = view?.scrollDOM
  if (!scroller) return false
  const clamped = Number.isFinite(ratio) ? Math.max(0, Math.min(1, ratio)) : 0
  const target = clamped * Math.max(0, scroller.scrollHeight - scroller.clientHeight)
  if (Math.abs(scroller.scrollTop - target) <= 1) return false
  scroller.scrollTop = target
  return true
}

function focus() {
  view?.focus()
}

function captureScroll() {
  const editor = view
  if (!editor || !editor.scrollDOM.clientHeight) return
  const { doc } = editor.state
  const snapshot = editor.scrollSnapshot()
  return () => {
    if (view === editor && editor.state.doc === doc) editor.dispatch({ effects: snapshot })
  }
}

function insertText(text: string): boolean {
  if (!view || props.readonly) return false
  const { from, to } = view.state.selection.main
  view.dispatch({ changes: { from, to, insert: text }, selection: { anchor: from + text.length } })
  view.focus()
  return true
}

function wrapSelection(prefix: string, suffix = prefix, placeholder = '文本') {
  if (!view || props.readonly) return
  const { from, to } = view.state.selection.main
  const selected = view.state.sliceDoc(from, to) || placeholder
  const insert = `${prefix}${selected}${suffix}`
  view.dispatch({
    changes: { from, to, insert },
    selection: { anchor: from + prefix.length, head: from + prefix.length + selected.length },
  })
  view.focus()
}

function insertLinePrefix(prefix: string) {
  if (!view || props.readonly) return
  const { from } = view.state.selection.main
  const line = view.state.doc.lineAt(from)
  const hasPrefix = line.text.startsWith(prefix)
  view.dispatch({
    changes: hasPrefix
      ? { from: line.from, to: line.from + prefix.length, insert: '' }
      : { from: line.from, to: line.from, insert: prefix },
    selection: {
      anchor: hasPrefix ? Math.max(line.from, from - prefix.length) : from + prefix.length,
    },
  })
  view.focus()
}

function insertLink() {
  if (!view || props.readonly) return
  const { from, to } = view.state.selection.main
  const label = view.state.sliceDoc(from, to) || '链接文字'
  const urlPlaceholder = 'https://'
  const insert = `[${label}](${urlPlaceholder})`
  const urlStart = from + label.length + 3
  view.dispatch({
    changes: { from, to, insert },
    selection: { anchor: urlStart, head: urlStart + urlPlaceholder.length },
  })
  view.focus()
}

function insertMath() {
  if (!view || props.readonly) return
  const { from, to } = view.state.selection.main
  const selected = view.state.sliceDoc(from, to)
  if (selected && !selected.includes('\n')) {
    const insert = `$${selected}$`
    view.dispatch({
      changes: { from, to, insert },
      selection: { anchor: from + 1, head: from + 1 + selected.length },
    })
  } else {
    const body = selected || 'x^2 + y^2 = z^2'
    const insert = `\n$$\n${body}\n$$\n`
    const bodyStart = from + 4
    view.dispatch({
      changes: { from, to, insert },
      selection: { anchor: bodyStart, head: bodyStart + body.length },
    })
  }
  view.focus()
}

function insertHtmlTag(tag: 'div' | 'table' | 'a' | 'code') {
  if (!view || props.readonly) return
  const { from, to } = view.state.selection.main
  const selected = view.state.sliceDoc(from, to)
  if (tag === 'div') {
    const body = selected || '内容'
    const prefix = '<div>\n  '
    const insert = `${prefix}${body}\n</div>`
    view.dispatch({
      changes: { from, to, insert },
      selection: { anchor: from + prefix.length, head: from + prefix.length + body.length },
    })
  } else if (tag === 'table') {
    const insert =
      '<table>\n  <thead>\n    <tr><th>列 1</th><th>列 2</th></tr>\n  </thead>\n  <tbody>\n    <tr><td>内容</td><td>内容</td></tr>\n  </tbody>\n</table>'
    view.dispatch({
      changes: { from, to, insert },
      selection: { anchor: from + insert.length },
    })
  } else if (tag === 'a') {
    const label = selected || '链接文字'
    const urlPlaceholder = 'https://'
    const prefix = '<a href="'
    const insert = `${prefix}${urlPlaceholder}">${label}</a>`
    view.dispatch({
      changes: { from, to, insert },
      selection: { anchor: from + prefix.length, head: from + prefix.length + urlPlaceholder.length },
    })
  } else {
    const body = selected || 'code'
    const prefix = '<code>'
    const insert = `${prefix}${body}</code>`
    view.dispatch({
      changes: { from, to, insert },
      selection: { anchor: from + prefix.length, head: from + prefix.length + body.length },
    })
  }
  view.focus()
}

function undo() {
  if (!view || props.readonly || !undoCommand) return
  undoCommand(view)
  view.focus()
}

function redo() {
  if (!view || props.readonly || !redoCommand) return
  redoCommand(view)
  view.focus()
}

defineExpose({
  getScrollRatio,
  captureScroll,
  scrollToRatio,
  focus,
  insertText,
  wrapSelection,
  insertLinePrefix,
  insertLink,
  insertMath,
  insertHtmlTag,
  undo,
  redo,
})

onMounted(async () => {
  const [
    { EditorView, basicSetup },
    { Compartment, EditorState },
    { markdown },
    { html },
    commands,
  ] = await Promise.all([
    import('codemirror'),
    import('@codemirror/state'),
    import('@codemirror/lang-markdown'),
    import('@codemirror/lang-html'),
    import('@codemirror/commands'),
  ])
  if (destroyed || !host.value) return
  EditorViewCtor = EditorView
  EditorStateCtor = EditorState
  markdownExt = markdown
  htmlExt = html
  languageCompartment = new Compartment()
  readonlyCompartment = new Compartment()
  wrappingCompartment = new Compartment()
  themeCompartment = new Compartment()
  undoCommand = commands.undo
  redoCommand = commands.redo
  // Read latest props after async module loading completes.
  const currentLanguage = props.language
  const currentReadonly = props.readonly
  const currentWrapping = wrappingEnabled.value
  const currentCompact = props.compact
  view = new EditorView({
    state: EditorState.create({
      doc: props.modelValue,
      extensions: [
        basicSetup,
        languageCompartment.of(buildLanguageExtension(currentLanguage)),
        readonlyCompartment.of(buildReadonlyExtension(currentReadonly)),
        wrappingCompartment.of(currentWrapping ? EditorView.lineWrapping : []),
        themeCompartment.of(buildThemeExtension(currentCompact)),
        EditorView.updateListener.of(update => {
          if (update.docChanged) emit('update:modelValue', update.state.doc.toString())
        }),
      ],
    }),
    parent: host.value,
  })
  view.scrollDOM.addEventListener('scroll', onScroll, { passive: true })
  // 软键盘可能在最后一次输入之后才缩小编辑区。仅跟随当前编辑器的光标，不改选区和撤销栈。
  let height = view.scrollDOM.clientHeight
  resize = new ResizeObserver(([entry]) => {
    const previous = height
    height = entry.contentRect.height
    if (height > 0 && (!previous || height < previous) && layoutState.keyboardOpen && view?.hasFocus) {
      view.dispatch({ effects: EditorView.scrollIntoView(view.state.selection.main.head) })
    }
  })
  resize.observe(view.scrollDOM)
})

watch(
  () => [props.lineWrapping, props.compact, props.language, props.readonly, props.label],
  () => { reconfigureEditor() },
)

watch(() => props.modelValue, value => {
  if (!view || view.state.doc.toString() === value) return
  view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: value } })
})

watch(() => layoutState.keyboardOpen, open => {
  if (open && view?.hasFocus && EditorViewCtor) {
    view.dispatch({ effects: EditorViewCtor.scrollIntoView(view.state.selection.main.head) })
  }
}, { flush: 'post' })

onBeforeUnmount(() => {
  destroyed = true
  resize?.disconnect()
  view?.scrollDOM.removeEventListener('scroll', onScroll)
  view?.destroy()
  view = null
})
</script>

<template>
  <div
    ref="host"
    class="source-editor"
    :data-language="language"
    :data-readonly="readonly ? 'true' : 'false'"
    :data-line-wrapping="wrappingEnabled ? 'true' : 'false'"
    :data-compact="compact ? 'true' : 'false'"
    aria-label="文档源码编辑器"
  />
</template>
