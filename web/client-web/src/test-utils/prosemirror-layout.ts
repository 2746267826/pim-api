const rect = {
  x: 0,
  y: 0,
  top: 0,
  left: 0,
  right: 1,
  bottom: 1,
  width: 1,
  height: 1,
  toJSON: () => ({}),
} as DOMRect

type LayoutPrototype = {
  getClientRects?: () => DOMRectList
  getBoundingClientRect?: () => DOMRect
}

export function installProseMirrorLayoutStubs() {
  if (typeof document.elementFromPoint !== 'function') {
    Object.defineProperty(document, 'elementFromPoint', {
      configurable: true,
      value: () => document.querySelector('[data-testid="continuous-note-editor"]') ?? document.body,
    })
  }
  for (const prototype of [Node.prototype, Range.prototype]) {
    const layoutPrototype = prototype as unknown as LayoutPrototype
    if (typeof layoutPrototype.getClientRects !== 'function') {
      Object.defineProperty(prototype, 'getClientRects', {
        configurable: true,
        value: () => [rect] as unknown as DOMRectList,
      })
    }
    if (typeof layoutPrototype.getBoundingClientRect !== 'function') {
      Object.defineProperty(prototype, 'getBoundingClientRect', {
        configurable: true,
        value: () => rect,
      })
    }
  }
}

export function insertTextAtEndOfProseMirrorEditor(editor: HTMLElement, text: string) {
  const paragraphs = editor.querySelectorAll<HTMLElement>('[data-pim-markdown-block-id] p')
  const paragraph = paragraphs.item(paragraphs.length - 1)
  if (!paragraph) throw new Error('ProseMirror editor has no Markdown paragraph')

  editor.focus()
  const textNode = document.createTextNode(text)
  paragraph.append(textNode)
  const range = document.createRange()
  range.setStart(textNode, text.length)
  range.collapse(true)
  const selection = window.getSelection()
  selection?.removeAllRanges()
  selection?.addRange(range)
  editor.dispatchEvent(new Event('input', { bubbles: true }))
}
