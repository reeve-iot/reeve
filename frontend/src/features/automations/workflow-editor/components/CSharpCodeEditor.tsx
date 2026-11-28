import { useEffect, useRef } from 'react'
import { autocompletion } from '@codemirror/autocomplete'
import { makeCsharpCompletionSource, type ScriptCompletionData } from './csharpCompletions'
import { useTheme, useColorScheme } from '@mui/material/styles'
import { EditorState } from '@codemirror/state'
import {
  EditorView,
  lineNumbers,
  keymap,
} from '@codemirror/view'
import { defaultKeymap, history, historyKeymap, indentWithTab } from '@codemirror/commands'
import { StreamLanguage, syntaxHighlighting, HighlightStyle } from '@codemirror/language'
import { csharp } from '@codemirror/legacy-modes/mode/clike'
import { tags } from '@lezer/highlight'
import { tokens } from '../../../../lib/brandTokens'

export interface CSharpCodeEditorProps {
  value: string
  onChange: (next: string) => void
  height?: string
  readOnly?: boolean
  ariaLabel?: string
  completion?: ScriptCompletionData
}

export default function CSharpCodeEditor({
  value,
  onChange,
  height = '200px',
  readOnly = false,
  ariaLabel = 'C# code editor',
  completion,
}: CSharpCodeEditorProps) {
  const theme = useTheme()
  const { colorScheme } = useColorScheme()
  const isDark = colorScheme === 'dark'
  const t = isDark ? tokens.dark : tokens.light
  const containerRef = useRef<HTMLDivElement>(null)
  const viewRef = useRef<EditorView | null>(null)
  const onChangeRef = useRef(onChange)
  useEffect(() => {
    onChangeRef.current = onChange
  })

  const completionRef = useRef<ScriptCompletionData | null>(completion ?? null)
  useEffect(() => {
    completionRef.current = completion ?? null
  }, [completion])
  const completionEnabledRef = useRef(completion !== undefined)

  useEffect(() => {
    if (!containerRef.current) return

    const { typography } = theme

    const lightHighlight = HighlightStyle.define([
      { tag: tags.keyword, color: '#0000FF', fontWeight: 'bold' },
      { tag: [tags.typeName, tags.className], color: '#267f99' },
      { tag: tags.string, color: '#a31515' },
      { tag: tags.comment, color: '#008000', fontStyle: 'italic' },
      { tag: tags.number, color: '#098658' },
      { tag: tags.operator, color: t.textDim },
      { tag: tags.propertyName, color: '#001080' },
      { tag: tags.function(tags.name), color: '#795E26' },
    ])

    const darkHighlight = HighlightStyle.define([
      { tag: tags.keyword, color: '#C9A267', fontWeight: 'bold' },
      { tag: [tags.typeName, tags.className], color: '#7FB89A' },
      { tag: tags.string, color: '#5FB089' },
      { tag: tags.comment, color: '#8A9E95', fontStyle: 'italic' },
      { tag: tags.number, color: '#D9B97E' },
      { tag: tags.operator, color: t.textDim },
      { tag: tags.propertyName, color: '#9DB0A6' },
      { tag: tags.function(tags.name), color: '#D2A969' },
    ])

    const highlightStyle = isDark ? darkHighlight : lightHighlight

    const monoFamily = '"Cascadia Code", "Fira Code", "Consolas", monospace'

    const editorTheme = EditorView.theme({
      '&': {
        fontFamily: monoFamily,
        fontSize: '12px',
        height,
        overflow: 'auto',
        border: `1px solid ${t.border}`,
        borderRadius: '4px',
        backgroundColor: t.surface,
        color: t.text,
      },
      '.cm-content': {
        fontFamily: monoFamily,
        fontSize: '12px',
        minHeight: height,
        caretColor: t.text,
      },
      '.cm-gutters': {
        backgroundColor: t.bg,
        color: t.textDim,
        border: 'none',
        borderRight: `1px solid ${t.border}`,
        fontSize: '11px',
        fontFamily: monoFamily,
      },
      '.cm-lineNumbers .cm-gutterElement': {
        paddingRight: '8px',
      },
      '.cm-activeLine': {
        backgroundColor: `${t.primary}14`,
      },
      '.cm-selectionBackground, .cm-focused .cm-selectionBackground': {
        backgroundColor: `${t.primary}33`,
      },
      '.cm-cursor': {
        borderLeftColor: t.text,
      },
      '&, .cm-editor': {
        fontFamily: typography.fontFamily ?? monoFamily,
      },
    })

    const state = EditorState.create({
      doc: value,
      extensions: [
        StreamLanguage.define(csharp),
        syntaxHighlighting(highlightStyle),
        ...(completionEnabledRef.current
          ? [
              autocompletion({
                override: [makeCsharpCompletionSource(completionRef)],
                activateOnTyping: true,
              }),
            ]
          : []),
        lineNumbers(),
        history(),
        keymap.of([...defaultKeymap, ...historyKeymap, indentWithTab]),
        EditorView.contentAttributes.of({ 'aria-label': ariaLabel }),
        EditorState.readOnly.of(readOnly),
        EditorView.editable.of(!readOnly),
        editorTheme,
        EditorView.updateListener.of((update) => {
          if (update.docChanged) {
            onChangeRef.current(update.state.doc.toString())
          }
        }),
      ],
    })

    const view = new EditorView({
      state,
      parent: containerRef.current,
    })

    viewRef.current = view

    return () => {
      view.destroy()
      viewRef.current = null
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [
    height,
    readOnly,
    ariaLabel,
    colorScheme,
    theme,
  ])

  useEffect(() => {
    const view = viewRef.current
    if (!view) return

    const current = view.state.doc.toString()
    if (current === value) return

    view.dispatch({
      changes: { from: 0, to: current.length, insert: value },
    })
  }, [value])

  return <div ref={containerRef} />
}
