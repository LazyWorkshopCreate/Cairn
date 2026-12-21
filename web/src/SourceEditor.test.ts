import { createApp, defineComponent, h, nextTick, ref } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SourceEditor from './SourceEditor.vue'

describe('SourceEditor MS1 compact wrapping & formatting helpers', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    document.body.innerHTML = ''
  })

  it('enables line wrapping and compact attributes and executes markdown formatting + undo/redo', async () => {
    // happy-dom fires selectionchange synchronously inside Selection.addRange during CodeMirror updates when focused.
    const focusSpy = vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(() => {})
    const content = ref('Hello world')
    const compact = ref(true)
    const lineWrapping = ref(true)
    const editorRef = ref<InstanceType<typeof SourceEditor> | null>(null)

    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(SourceEditor, {
              ref: editorRef,
              modelValue: content.value,
              language: 'markdown',
              readonly: false,
              compact: compact.value,
              lineWrapping: lineWrapping.value,
              'onUpdate:modelValue': (v: string) => {
                content.value = v
              },
            })
        },
      }),
    )
    app.mount(mount)
    await vi.waitFor(() => expect(mount.querySelector('.cm-lineWrapping')).not.toBeNull())

    const host = mount.querySelector<HTMLElement>('.source-editor')
    expect(host?.querySelector('.cm-content')?.getAttribute('aria-label')).toBe('文档源码')
    expect(host?.dataset.lineWrapping).toBe('true')
    expect(host?.dataset.compact).toBe('true')

    editorRef.value?.insertLinePrefix('## ')
    await nextTick()
    expect(content.value).toBe('## Hello world')

    editorRef.value?.wrapSelection('**', '**', '加粗文本')
    await nextTick()
    expect(content.value).toContain('**加粗文本**')

    editorRef.value?.insertLink()
    await nextTick()
    expect(content.value).toContain('(https://)')

    editorRef.value?.insertMath()
    await nextTick()
    expect(content.value).toContain('$https://$')

    editorRef.value?.undo()
    await nextTick()
    expect(content.value).not.toContain('$https://$')

    editorRef.value?.redo()
    await nextTick()
    expect(content.value).toContain('$https://$')
    expect(focusSpy).toHaveBeenCalled()

    expect(editorRef.value?.insertText('{{date}}')).toBe(true)
    await nextTick()
    expect(content.value).toContain('{{date}}')

    compact.value = false
    lineWrapping.value = false
    await nextTick()
    expect(host?.dataset.lineWrapping).toBe('false')
    expect(host?.dataset.compact).toBe('false')

    app.unmount()
  })
})
