import { Decoration, EditorView, WidgetType } from '@codemirror/view'
import type { Extension } from '@codemirror/state'

const PROBLEM = 'cm-problem'

class MissingTextWidget extends WidgetType {
  eq() {
    return true
  }

  toDOM() {
    const element = document.createElement('span')
    element.className = PROBLEM
    element.textContent = '\u00a0'
    element.setAttribute('aria-hidden', 'true')
    return element
  }
}

function problemRange(view: EditorView, at: number) {
  let range = { from: at, to: Math.min(at + 1, view.state.doc.length) }
  for (const atomic of view.state.facet(EditorView.atomicRanges)) {
    atomic(view).between(at, at, (from, to) => {
      if (from <= at && at < to) range = { from, to }
    })
  }
  return range
}

export function problemDecoration(position: number | undefined): Extension {
  if (position === undefined) return []
  return EditorView.decorations.of((view) => {
    const at = Math.min(position, view.state.doc.length)
    const { from, to } = problemRange(view, at)
    const nothingToUnderline = view.state.sliceDoc(from, to).trim() === ''
    return Decoration.set(nothingToUnderline
      ? Decoration.widget({ widget: new MissingTextWidget(), side: 1 }).range(at)
      : Decoration.mark({ class: PROBLEM, inclusive: true }).range(from, to))
  })
}
