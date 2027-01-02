import { useEffect, useImperativeHandle, useLayoutEffect, useRef, type Ref } from 'react'
import Box from '@mui/material/Box'
import { Annotation, Compartment, EditorState, Transaction } from '@codemirror/state'
import { EditorView, keymap, placeholder as placeholderText } from '@codemirror/view'
import { defaultKeymap, history, historyKeymap, insertNewline, isolateHistory } from '@codemirror/commands'
import { referenceDecorations } from './referenceDecorations'
import { problemDecoration } from './problemDecoration'
import type { ReferenceNames } from '../../../helpers/helperReferences'

export interface ExpressionFieldHandle {
  replace: (from: number, to: number, insert: string) => void
  insert: (text: string) => void
  focus: () => void
}

export interface ExpressionTextFieldProps {
  value: string
  onChange: (next: string) => void
  names: ReferenceNames
  ariaLabel: string
  placeholder: string
  disabled: boolean
  problemAt: number | undefined
  ref?: Ref<ExpressionFieldHandle>
}

const fromHost = Annotation.define<boolean>()

const attributes = (ariaLabel: string, disabled: boolean) => [
  EditorView.contentAttributes.of({
    'aria-label': ariaLabel,
    'aria-disabled': String(disabled),
    'data-testid': 'expression-editor-input',
    spellcheck: 'false',
  }),
  EditorState.readOnly.of(disabled),
  EditorView.editable.of(!disabled),
]

function writeIds(view: EditorView, names: ReferenceNames, cursorKeeps: boolean) {
  const { from, to } = view.state.selection.main
  const changes = names.typed(view.state.doc.toString())
    .filter((typed) => !cursorKeeps || to <= typed.start || from >= typed.end)
  if (changes.length > 0) view.dispatch({ changes, annotations: isolateHistory.of('full') })
}

const fieldSx = {
  border: 1,
  borderColor: 'divider',
  borderRadius: 1,
  '&:focus-within': { borderColor: 'primary.main', outline: '1px solid', outlineColor: 'primary.main' },
  '& .cm-editor': { outline: 'none' },
  '& .cm-editor .cm-scroller': { fontFamily: 'monospace', fontSize: 12, lineHeight: '18px', maxHeight: 160 },
  '& .cm-editor .cm-content': { minHeight: 36, padding: '8px 0', color: 'text.primary', caretColor: 'var(--mui-palette-text-primary)' },
  '& .cm-editor .cm-line': { padding: '0 12px' },
  '& .cm-editor .cm-placeholder': { color: 'text.disabled' },
  '& .cm-editor .cm-reference': { bgcolor: 'action.selected', borderRadius: 0.5, px: 0.5 },
  '& .cm-editor .cm-reference-gone': { color: 'warningText.main', textDecoration: 'underline dotted' },
  '& .cm-editor .cm-problem': { textDecoration: 'underline wavy', textDecorationColor: 'var(--mui-palette-errorText-main)' },
  '& .cm-editor .cm-reference-gone:focus::after': { content: '" (" attr(data-reference) ")"' },
}

export default function ExpressionTextField({
  value, onChange, names, ariaLabel, placeholder, disabled, problemAt, ref,
}: ExpressionTextFieldProps) {
  const containerRef = useRef<HTMLDivElement>(null)
  const viewRef = useRef<EditorView | null>(null)
  const namesRef = useRef(names)
  const edited = useRef(false)
  const onChangeRef = useRef(onChange)
  const initial = useRef({ value, names, ariaLabel, placeholder, disabled, problemAt })
  const compartments = useRef({ names: new Compartment(), attributes: new Compartment(), placeholder: new Compartment(), problem: new Compartment() })

  useLayoutEffect(() => {
    onChangeRef.current = onChange
    namesRef.current = names
  })

  useEffect(() => {
    const start = initial.current
    const { current } = compartments
    const view = new EditorView({
      parent: containerRef.current!,
      dispatchTransactions: (transactions, target) => {
        target.update(transactions)
        const restored = transactions.some((transaction) =>
          transaction.annotation(fromHost) || transaction.isUserEvent('undo') || transaction.isUserEvent('redo'))
        const changed = transactions.some((transaction) => transaction.docChanged)
        if (restored) edited.current = false
        else if (changed) edited.current = true
        const moved = changed || transactions.some((transaction) => transaction.selection !== undefined)
        if (edited.current && moved) writeIds(target, namesRef.current, true)
      },
      state: EditorState.create({
        doc: start.value,
        selection: { anchor: start.value.length },
        extensions: [
          history(),
          keymap.of([{ key: 'Enter', run: insertNewline }, ...defaultKeymap, ...historyKeymap]),
          EditorView.lineWrapping,
          current.names.of(referenceDecorations(start.names)),
          current.attributes.of(attributes(start.ariaLabel, start.disabled)),
          current.placeholder.of(placeholderText(start.placeholder)),
          current.problem.of(problemDecoration(start.problemAt)),
          EditorView.domEventHandlers({
            blur: (_event, target) => {
              if (edited.current) writeIds(target, namesRef.current, false)
            },
          }),
          EditorView.updateListener.of((update) => {
            if (update.docChanged && !update.transactions.some((transaction) => transaction.annotation(fromHost))) {
              onChangeRef.current(update.state.doc.toString())
            }
          }),
        ],
      }),
    })
    viewRef.current = view
    return () => {
      view.destroy()
      viewRef.current = null
    }
  }, [])

  useLayoutEffect(() => {
    const view = viewRef.current
    if (!view || view.state.doc.toString() === value) return
    view.dispatch({
      changes: { from: 0, to: view.state.doc.length, insert: value },
      selection: { anchor: value.length },
      annotations: [fromHost.of(true), Transaction.addToHistory.of(false)],
    })
  }, [value])

  useEffect(() => {
    viewRef.current?.dispatch({ effects: compartments.current.names.reconfigure(referenceDecorations(names)) })
  }, [names])

  useEffect(() => {
    viewRef.current?.dispatch({ effects: compartments.current.attributes.reconfigure(attributes(ariaLabel, disabled)) })
  }, [ariaLabel, disabled])

  useEffect(() => {
    viewRef.current?.dispatch({ effects: compartments.current.placeholder.reconfigure(placeholderText(placeholder)) })
  }, [placeholder])

  useEffect(() => {
    viewRef.current?.dispatch({ effects: compartments.current.problem.reconfigure(problemDecoration(problemAt)) })
  }, [problemAt])

  useImperativeHandle(ref, () => {
    const replace = (from: number, to: number, insert: string) => {
      viewRef.current?.dispatch({ changes: { from, to, insert }, selection: { anchor: from + insert.length }, userEvent: 'input' })
    }
    return {
      replace,
      insert: (text) => {
        const range = viewRef.current?.state.selection.main
        if (range) replace(range.from, range.to, text)
      },
      focus: () => viewRef.current?.focus(),
    }
  }, [])

  return <Box ref={containerRef} sx={fieldSx} />
}
