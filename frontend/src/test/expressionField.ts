import { EditorView } from '@codemirror/view'
import { act, screen } from '@testing-library/react'

const viewOf = (field: HTMLElement) => {
  const view = EditorView.findFromDOM(field)
  if (!view) throw new Error('No expression editor at this element.')
  return view
}

export const findExpressionField = () => screen.findByTestId('expression-editor-input')

export const expressionText = (field: HTMLElement) => viewOf(field).state.doc.toString()

export function selectExpressionText(field: HTMLElement, anchor: number, head = anchor) {
  act(() => { viewOf(field).dispatch({ selection: { anchor, head } }) })
}

export function clearExpressionText(field: HTMLElement) {
  act(() => {
    const view = viewOf(field)
    view.dispatch({ changes: { from: 0, to: view.state.doc.length }, userEvent: 'delete' })
  })
}
