import { Decoration, EditorView, MatchDecorator, ViewPlugin, WidgetType, type DecorationSet, type ViewUpdate } from '@codemirror/view'
import type { Extension } from '@codemirror/state'
import type { NamedReference, ReferenceNames } from '../../../helpers/helperReferences'

const REFERENCE = /\$\{\s*(device|deviceRaw|helper)\.([0-9a-fA-F]{32})(?![0-9A-Za-z_])/g

class ReferenceWidget extends WidgetType {
  private readonly id: string
  private readonly named: NamedReference

  constructor(id: string, named: NamedReference) {
    super()
    this.id = id
    this.named = named
  }

  eq(other: ReferenceWidget) {
    return other.id === this.id && other.named.name === this.named.name && other.named.gone === this.named.gone
  }

  toDOM() {
    const element = document.createElement('span')
    element.className = this.named.gone ? 'cm-reference cm-reference-gone' : 'cm-reference'
    element.textContent = this.named.name
    if (this.named.gone) {
      element.title = this.id
      element.tabIndex = 0
      element.dataset.reference = this.id
    }
    return element
  }

  ignoreEvent() {
    return false
  }
}

export function referenceDecorations(names: ReferenceNames): Extension {
  const matcher = new MatchDecorator({
    regexp: REFERENCE,
    decorate: (add, from, _to, match, view) => {
      const [whole, root = '', id = ''] = match
      const end = from + whole.length
      const named = names.of(root, id, view.state.sliceDoc(end, end + 1) === '.')
      if (named === undefined) return
      add(end - id.length, end, Decoration.replace({ widget: new ReferenceWidget(id, named) }))
    },
  })
  const plugin = ViewPlugin.fromClass(
    class {
      decorations: DecorationSet

      constructor(view: EditorView) {
        this.decorations = matcher.createDeco(view)
      }

      update(update: ViewUpdate) {
        this.decorations = matcher.updateDeco(update, this.decorations)
      }
    },
    {
      decorations: (value) => value.decorations,
      provide: (self) => EditorView.atomicRanges.of((view) => view.plugin(self)?.decorations ?? Decoration.none),
    },
  )
  return plugin
}
