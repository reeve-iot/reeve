import React, { Suspense, lazy, useEffect, useMemo, useRef, useState } from 'react'
import { Autocomplete, Box, Button, TextField, Typography, List, ListItemButton, ListItemText, Menu, MenuItem, Paper, Skeleton, createFilterOptions, type FilterOptionsState } from '@mui/material'
import { apiClient } from '../../../../lib/api'
import { describePreviousReads, previousReadProblem, type UpstreamNode } from '../library/upstreamOutputs'
import { referenceNames, shownAt } from '../../../helpers/helperReferences'
import type { ExpressionFieldHandle } from './ExpressionTextField'

const ExpressionTextField = lazy(() => import('./ExpressionTextField'))

export interface ExpressionAutocompleteNode {
  readonly name: string
  readonly type?: string
  readonly children?: readonly ExpressionAutocompleteNode[] | null
  readonly description?: string | null
  readonly label?: string | null
  readonly reference?: string | null
}

export interface InsertableValue {
  readonly key: string
  readonly label: string
  readonly read: string
  readonly hint?: string | null
  readonly disabled?: boolean
}

export interface ExpressionEditorProps {
  value: string
  onChange: (next: string) => void
  schema?: readonly ExpressionAutocompleteNode[]
  contextScope?: string
  disabled?: boolean
  ariaLabel?: string
  previewFn?: (body: string, scope: string) => Promise<PreviewOutcome>
  debounceMs?: number
  upstream?: readonly UpstreamNode[]
  compileFindings?: readonly string[]
  scopeVariables?: readonly string[]
  insertables?: readonly InsertableValue[]
}

export interface PreviewOutcome {
  ok: boolean
  value?: unknown
  type?: string | null
  error?: {
    message: string
    position?: number | null
    suggestion?: string | null
    ruleId?: string | null
  } | null
}

const visuallyHiddenSx = { position: 'absolute', width: '1px', height: '1px', margin: -1, overflow: 'hidden', clip: 'rect(0 0 0 0)', whiteSpace: 'nowrap' } as const
const OUT_OF_SCOPE = 'expression-out-of-scope'
const RUNTIME_ERROR = 'expression-runtime-error'
const RUN_VALUE_READ = /\$\{\s*(previous|parameter|trigger)[.[]/
const TRIGGER_READ = /\$\{trigger\.([^}]+)\}/g
const READ_ROOT = /\$\{\s*([^\s.[\]}]+)/g
const NO_SCOPE_VARIABLES: readonly string[] = []

const triggerReads = (body: string) => [...new Set([...body.matchAll(TRIGGER_READ)].map(([, key = '']) => `trigger.${key}`))]

const scopeVariableReads = (body: string, declared: readonly string[]) =>
  [...new Set([...body.matchAll(READ_ROOT)].map(([, root = '']) => root))].filter((root) => declared.includes(root))

function previewStandsInForRunValue(body: string, preview: PreviewOutcome, scopeVariables: readonly string[]): boolean {
  if (!RUN_VALUE_READ.test(body) && scopeVariableReads(body, scopeVariables).length === 0) return false
  if (preview.ok) return triggerReads(body).length > 0
  const rule = preview.error?.ruleId
  return rule === OUT_OF_SCOPE || rule === RUNTIME_ERROR
}

function withUpstream(
  schema: readonly ExpressionAutocompleteNode[] | undefined,
  upstream: readonly UpstreamNode[] | undefined,
): readonly ExpressionAutocompleteNode[] | undefined {
  if (!schema || !upstream) return schema
  const children = upstream.filter((n) => n.referenceable).map((n) => ({
    name: n.id,
    type: n.label,
    children: n.outputs.map((o) => ({ name: o.name, type: o.type ?? 'value' })),
  }))
  return schema.map((root) => (root.name === 'previous' ? { ...root, children } : root))
}

const previousRead = (nodeId: string, output: string) => '${previous.' + nodeId + '.' + output + '}'

const upstreamValues = (upstream: readonly UpstreamNode[]): InsertableValue[] =>
  upstream.flatMap((node) => node.outputs.map((output) => ({
    key: `${node.id}-${output.name}`,
    label: `${node.label} → ${output.name}`,
    read: previousRead(node.id, output.name),
    hint: node.referenceable
      ? (output.type ?? null)
      : "This block's id cannot be read by an expression: add the block again to read it",
    disabled: !node.referenceable,
  })))

const SHOWN_VALUES = 100

const matchWord = createFilterOptions<InsertableValue>({
  stringify: (value) => `${value.label} ${value.hint ?? ''}`,
})

const filterValues = (options: InsertableValue[], state: FilterOptionsState<InsertableValue>) =>
  state.inputValue
    .split(/\s+/)
    .filter(Boolean)
    .reduce((left, word) => matchWord(left, { ...state, inputValue: word }), options)
    .slice(0, SHOWN_VALUES)

const segmentOf = (node: ExpressionAutocompleteNode) => node.reference ?? node.name

const shownName = (node: ExpressionAutocompleteNode) => node.label ?? node.name

const findSegment = (level: readonly ExpressionAutocompleteNode[], segment: string) =>
  level.find((n) => n.name === segment || n.reference === segment)

function writtenPath(schema: readonly ExpressionAutocompleteNode[], segments: readonly string[]): string[] {
  let level = schema
  return segments.map((segment) => {
    const node = findSegment(level, segment)
    level = node?.children ?? []
    return node ? segmentOf(node) : segment
  })
}

const CLOCK_PLACEHOLDER = '${now.localhour} >= 22'
const READABLE_OUTPUT_NAME = /^[\p{L}\p{Nd}_]+$/u
const ASTRAL = /[\u{10000}-\u{10FFFF}]/u
const COMPARISON_BY_TERM: ReadonlyMap<string, string> = new Map([['Boolean', ' == true'], ['Int', ' > 0'], ['Number', ' > 0']])

const isReadableOutputName = (name: string) => READABLE_OUTPUT_NAME.test(name) && !ASTRAL.test(name)

function expressionPlaceholder(upstream: readonly UpstreamNode[] | undefined): string {
  for (const node of upstream ?? []) {
    if (!node.referenceable) continue
    for (const output of node.outputs) {
      const comparison = output.type === undefined ? undefined : COMPARISON_BY_TERM.get(output.type)
      if (comparison !== undefined && isReadableOutputName(output.name)) {
        return previousRead(node.id, output.name) + comparison
      }
    }
  }
  return CLOCK_PLACEHOLDER
}

interface SuggestionState {
  open: boolean
  prefix: string
  matches: ExpressionAutocompleteNode[]
}

function resolveSuggestions(
  buffer: string,
  schema: readonly ExpressionAutocompleteNode[] | undefined,
): SuggestionState {
  if (!schema) return { open: false, prefix: '', matches: [] }

  const open = buffer.lastIndexOf('${')
  if (open < 0) return { open: false, prefix: '', matches: [] }
  const close = buffer.indexOf('}', open)
  if (close >= 0) return { open: false, prefix: '', matches: [] }

  const dotted = buffer.slice(open + 2)
  const segments = dotted.split('.')
  const partial = segments.at(-1)!
  let level: readonly ExpressionAutocompleteNode[] = schema
  for (let i = 0; i < segments.length - 1; i++) {
    const exact = findSegment(level, segments[i]!)
    if (!exact?.children) return { open: false, prefix: dotted, matches: [] }
    level = exact.children
  }
  const matches = level.filter((n) =>
    shownName(n).startsWith(partial) || n.name.startsWith(partial),
  )
  return { open: matches.length > 0, prefix: dotted, matches: [...matches] }
}

export const ExpressionEditor: React.FC<ExpressionEditorProps> = ({
  value,
  onChange,
  schema,
  contextScope = 'global',
  disabled,
  ariaLabel = 'Expression body',
  previewFn,
  debounceMs = 250,
  upstream,
  compileFindings,
  scopeVariables = NO_SCOPE_VARIABLES,
  insertables,
}) => {
  const [preview, setPreview] = useState<(PreviewOutcome & { body: string }) | null>(null)
  const [pending, setPending] = useState(false)
  const [insertAnchor, setInsertAnchor] = useState<HTMLElement | null>(null)
  const debounceRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const fieldRef = useRef<ExpressionFieldHandle | null>(null)
  const focusAfterMenu = useRef(false)
  const names = useMemo(() => referenceNames(schema), [schema])

  const effectiveSchema = useMemo(() => withUpstream(schema, upstream), [schema, upstream])
  const suggestions = useMemo(() => resolveSuggestions(value, effectiveSchema), [value, effectiveSchema])
  const runOnly = upstream !== undefined && preview !== null && previewStandsInForRunValue(value, preview, scopeVariables)
  const runHint = runOnly ? previousReadProblem(value, upstream) : null
  const problemAt = !runOnly && preview?.body === value && !preview.ok ? preview.error?.position ?? undefined : undefined
  const placeholder = useMemo(() => expressionPlaceholder(upstream), [upstream])
  const upstreamMenu = useMemo(() => (insertables ? undefined : upstream && upstreamValues(upstream)), [insertables, upstream])

  useEffect(() => {
    if (!focusAfterMenu.current || insertAnchor !== null) return
    focusAfterMenu.current = false
    fieldRef.current?.focus()
  }, [insertAnchor])

  useEffect(() => {
    if (debounceRef.current) clearTimeout(debounceRef.current)
    debounceRef.current = setTimeout(async () => {
      if (value.trim().length === 0) {
        setPreview(null)
        setPending(false)
        return
      }
      setPending(true)
      try {
        if (previewFn) {
          const r = await previewFn(value, contextScope)
          setPreview({ ...r, body: value })
        } else {
          const r = await apiClient.expressions.preview({
            expression: `expr:${value}`,
            contextScope,
          })
          setPreview({
            body: value,
            ok: r.ok,
            value: r.value,
            type: r.type ?? null,
            error: r.error ?? null,
          })
        }
      } catch (e) {
        setPreview({
          body: value,
          ok: false,
          error: { message: e instanceof Error ? e.message : 'request failed' },
        })
      } finally {
        setPending(false)
      }
    }, debounceMs)
    return () => {
      if (debounceRef.current) clearTimeout(debounceRef.current)
    }
  }, [value, contextScope, debounceMs, previewFn])

  const applySuggestion = (suggestion: ExpressionAutocompleteNode) => {
    const open = value.lastIndexOf('${')
    if (open < 0) return
    const dotted = value.slice(open + 2)
    const typed = dotted.split('.').slice(0, -1)
    const segments = [...writtenPath(effectiveSchema ?? [], typed), segmentOf(suggestion)]
    fieldRef.current?.replace(open + 2, value.length, segments.join('.'))
    fieldRef.current?.focus()
  }

  const insertRead = (read: string) => {
    fieldRef.current?.insert(read)
    if (insertAnchor === null) {
      fieldRef.current?.focus()
      return
    }
    focusAfterMenu.current = true
    setInsertAnchor(null)
  }

  return (
    <Box data-testid="expression-editor" sx={{ display: 'flex', flexDirection: 'column', gap: 0.5 }}>
      <Suspense fallback={<Skeleton variant="rounded" height={54} />}>
        <ExpressionTextField
          ref={fieldRef}
          value={value}
          onChange={onChange}
          names={names}
          ariaLabel={ariaLabel}
          placeholder={placeholder}
          disabled={disabled === true}
          problemAt={problemAt}
        />

        {insertables && (
          <ValuePicker values={insertables} disabled={disabled} onPick={insertRead} />
        )}

        {upstreamMenu && (
          <Box>
            <Button
              size="small"
              disabled={disabled || upstreamMenu.length === 0}
              onClick={(e) => setInsertAnchor(e.currentTarget)}
              data-testid="expression-insert-value"
            >
              Insert value
            </Button>
            <Menu anchorEl={insertAnchor} open={insertAnchor !== null} onClose={() => setInsertAnchor(null)}>
              {upstreamMenu.map((value) => (
                <MenuItem
                  key={value.key}
                  disabled={value.disabled}
                  onClick={() => insertRead(value.read)}
                  data-testid={`expression-insert-${value.key}`}
                >
                  <ListItemText primary={value.label} secondary={value.hint} />
                </MenuItem>
              ))}
            </Menu>
          </Box>
        )}
      </Suspense>

      {suggestions.open && (
        <Paper
          elevation={3}
          data-testid="expression-autocomplete"
          sx={{ maxHeight: 160, overflow: 'auto', mt: 0.5 }}
        >
          <List dense disablePadding>
            {suggestions.matches.map((m) => (
              <ListItemButton
                key={segmentOf(m)}
                onClick={() => applySuggestion(m)}
                data-testid={`expression-autocomplete-item-${m.name}`}
              >
                <ListItemText
                  primary={shownName(m)}
                  secondary={
                    m.description
                      ? `${m.type ?? 'namespace'} — ${m.description}`
                      : (m.type ?? 'namespace')
                  }
                />
              </ListItemButton>
            ))}
          </List>
        </Paper>
      )}

      <Box data-testid="expression-preview" sx={{ mt: 0.5, minHeight: 18 }}>
        {pending ? (
          <Typography variant="caption" color="textSecondary">
            evaluating…
          </Typography>
        ) : preview === null ? (
          <Typography variant="caption" color="textSecondary">
            preview will appear after you type
          </Typography>
        ) : runOnly ? (
          <RunOnlyOutcome
            note={runValueNote(value, upstream, scopeVariables)}
            hint={runHint}
            findings={compileFindings?.map(names.text)}
          />
        ) : preview.ok ? (
          <Typography variant="caption" color="successText">
            evaluates to: {formatValue(preview.value)} ({preview.type ?? 'Unknown'})
          </Typography>
        ) : (
          <Typography variant="caption" color="errorText">
            error: {names.text(preview.error?.message ?? 'unknown error')}
            {problemAt !== undefined && <Box component="span" sx={visuallyHiddenSx}>{` at ${shownAt(value, problemAt, names)}`}</Box>}
            {preview.error?.suggestion && ` — did you mean ${names.text(preview.error.suggestion)}?`}
          </Typography>
        )}
      </Box>
    </Box>
  )
}

const ValuePicker: React.FC<{
  values: readonly InsertableValue[]
  disabled: boolean | undefined
  onPick: (read: string) => void
}> = ({ values, disabled, onPick }) => {
  const [query, setQuery] = useState('')
  return (
    <Autocomplete
      size="small"
      options={values}
      value={null}
      inputValue={query}
      onInputChange={(_, next, reason) => setQuery(reason === 'input' ? next : '')}
      onChange={(_, picked) => {
        if (picked) onPick(picked.read)
      }}
      filterOptions={filterValues}
      getOptionLabel={(value) => value.label}
      getOptionKey={(value) => value.key}
      disabled={disabled || values.length === 0}
      blurOnSelect
      renderOption={({ key, ...props }, value) => (
        <li key={key} {...props} data-testid={`expression-insert-${value.key}`}>
          <ListItemText primary={value.label} secondary={value.hint} />
        </li>
      )}
      renderInput={(params) => (
        <TextField
          {...params}
          label="Insert value"
          helperText={values.length > SHOWN_VALUES ? `Shows ${SHOWN_VALUES} at a time: type to narrow the list` : undefined}
        />
      )}
    />
  )
}

const RunOnlyOutcome: React.FC<{ note: string; hint: string | null; findings: readonly string[] | undefined }> = ({
  note, hint, findings,
}) => {
  if (findings !== undefined && findings.length > 0) {
    return (
      <Box sx={{ display: 'flex', flexDirection: 'column' }}>
        {findings.map((finding) => (
          <Typography key={finding} variant="caption" color="errorText">error: {finding}</Typography>
        ))}
        {hint !== null && <Typography variant="caption" color="textSecondary">{hint}</Typography>}
      </Box>
    )
  }
  if (findings === undefined && hint !== null) {
    return <Typography variant="caption" color="warningText">check: {hint}</Typography>
  }
  return (
    <Typography variant="caption" color="textSecondary">
      {findings === undefined ? `${note} (not checked against the workflow yet)` : note}
    </Typography>
  )
}

function runValueNote(body: string, upstream: readonly UpstreamNode[], scopeVariables: readonly string[]): string {
  const reads = [...scopeVariableReads(body, scopeVariables), ...describePreviousReads(body, upstream), ...triggerReads(body)]
  return reads.length > 0
    ? `reads ${reads.join(', ')}: known only when the workflow runs`
    : 'reads values known only when the workflow runs'
}

function formatValue(v: unknown): string {
  if (v === null || v === undefined) return 'null'
  if (typeof v === 'string') return `"${v}"`
  if (typeof v === 'object') return JSON.stringify(v)
  if (typeof v === 'number' || typeof v === 'boolean' || typeof v === 'bigint') return String(v)
  return 'null'
}
