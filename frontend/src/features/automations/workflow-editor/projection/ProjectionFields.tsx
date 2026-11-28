import { useId, useMemo, useState } from 'react'
import {
  Alert, Box, Button, Checkbox, Collapse, FormControl, FormControlLabel, InputLabel, List, ListItemButton, ListItemText,
  MenuItem, Select, Switch, TextField, Typography,
} from '@mui/material'
import { usePortTypes } from '@reeve-iot/workflow-core'
import { suggestFromSample } from './sampleSuggestions'
import type { SampleReading, SampleSuggestion } from './sampleSuggestions'
import { projectionScalars, readProjectionType, writeProjectionType } from './projectionTypes'
import type { ProjectionAnalysis } from './useProjectionAnalysis'

export interface ProjectionFieldsValue {
  path: string
  jsonText: boolean
  type: string | undefined
}

export interface ProjectionFieldsProps {
  value: ProjectionFieldsValue
  typeMode: 'required' | 'optional' | 'hidden'
  onChange: (next: ProjectionFieldsValue) => void
  analysis: ProjectionAnalysis
  analysisNote?: string
}

const MONO = { fontFamily: 'monospace', fontSize: 12 } as const

function TypePicker({ value, required, onChange }: {
  value: string | undefined
  required: boolean
  onChange: (type: string | undefined) => void
}) {
  const registry = usePortTypes()
  const scalars = useMemo(() => projectionScalars(registry), [registry])
  const parts = value === undefined ? undefined : readProjectionType(value, registry)
  const labelId = useId()

  if (value !== undefined && parts === undefined) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Typography variant="body2" data-testid="projection-type-unreadable">
          Type <code>{value}</code> is not one the picker draws; the server grades it.
        </Typography>
        <Button size="small" onClick={() => { onChange(undefined) }}>Clear type</Button>
      </Box>
    )
  }

  const write = (next: Partial<NonNullable<typeof parts>>) => {
    const base = parts ?? { scalar: scalars[0] ?? '', nullable: false, collection: false }
    if (base.scalar === '' && next.scalar === undefined) return
    onChange(writeProjectionType({ ...base, ...next }))
  }

  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
      <FormControl size="small" sx={{ minWidth: 140 }} required={required}>
        <InputLabel id={labelId}>Type</InputLabel>
        <Select
          labelId={labelId}
          label="Type"
          value={parts?.scalar ?? ''}
          data-testid="projection-type"
          inputProps={{ 'aria-label': 'Projection type' }}
          onChange={(event) => {
            const scalar = event.target.value
            if (scalar === '') onChange(undefined)
            else write({ scalar })
          }}
        >
          {!required && <MenuItem value=""><em>From the target</em></MenuItem>}
          {scalars.map((scalar) => <MenuItem key={scalar} value={scalar}>{scalar}</MenuItem>)}
        </Select>
      </FormControl>
      <FormControlLabel
        control={<Checkbox size="small" checked={parts?.collection ?? false} disabled={parts === undefined}
          onChange={(event) => { write({ collection: event.target.checked }) }} />}
        label="Collection"
      />
      <FormControlLabel
        control={<Checkbox size="small" checked={parts?.nullable ?? false} disabled={parts === undefined}
          onChange={(event) => { write({ nullable: event.target.checked }) }} />}
        label="Nullable"
      />
    </Box>
  )
}

function SampleAssist({ onPick }: { onPick: (suggestion: SampleSuggestion) => void }) {
  const [open, setOpen] = useState(false)
  const [text, setText] = useState('')
  const [reading, setReading] = useState<SampleReading | null>(null)

  return (
    <Box>
      <Button size="small" onClick={() => { setOpen((was) => !was) }} aria-expanded={open}>
        Suggest from a sample
      </Button>
      <Collapse in={open} unmountOnExit>
        <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1, mt: 1 }}>
          <TextField
            multiline minRows={3} size="small" fullWidth placeholder='{"count": 3, "tags": ["a"]}'
            value={text}
            onChange={(event) => { setText(event.target.value); setReading(null) }}
            slotProps={{ htmlInput: { 'aria-label': 'Sample JSON', style: MONO } }}
          />
          <Box>
            <Button size="small" variant="outlined" disabled={text.trim() === ''} onClick={() => { setReading(suggestFromSample(text)) }}>
              Suggest paths
            </Button>
          </Box>
          {reading && !reading.ok && <Alert severity="error" data-testid="projection-sample-error">{reading.message}</Alert>}
          {reading?.ok && (
            <List dense disablePadding data-testid="projection-suggestions">
              {reading.suggestions.map((suggestion) => (
                <ListItemButton key={`${suggestion.path}|${suggestion.mode ?? ''}`} onClick={() => { onPick(suggestion) }}
                  aria-label={`Use ${suggestion.path}${suggestion.mode ? ' as JSON text' : ''}`}>
                  <ListItemText
                    primary={`${suggestion.path}  ->  ${suggestion.type ?? 'type unknown'}${suggestion.mode ? ' (JSON text)' : ''}`}
                    secondary={suggestion.preview}
                    slotProps={{ primary: { sx: MONO } }}
                  />
                </ListItemButton>
              ))}
              {reading.truncated && <Typography variant="caption" color="textSecondary">Only the first suggestions are listed.</Typography>}
            </List>
          )}
          <Typography variant="caption" color="textSecondary">
            A suggestion is a proposal: the server grades the path and the type.
          </Typography>
        </Box>
      </Collapse>
    </Box>
  )
}

function Grading({ analysis, note }: { analysis: ProjectionAnalysis; note?: string }) {
  return (
    <Box data-testid="projection-grading" sx={{ display: 'flex', flexDirection: 'column', gap: 0.25 }}>
      {analysis.findings.map((message) => (
        <Typography key={message} variant="caption" color="errorText" data-testid="projection-finding">{message}</Typography>
      ))}
      {analysis.projection !== undefined && (
        <Typography variant="caption" color="textSecondary" data-testid="projection-term">
          The server reads this as {analysis.projection}.
        </Typography>
      )}
      {analysis.expression !== undefined && (
        <Typography variant="caption" color="textSecondary" data-testid="projection-expression-term">
          The server reads the expression as {analysis.expression}.
        </Typography>
      )}
      {analysis.freshness === 'stale' && (
        <Typography variant="caption" color="textSecondary">Graded before the latest edit.</Typography>
      )}
      {analysis.refusal !== undefined && (
        <Typography variant="caption" color="warningText" data-testid="projection-refusal">
          The server will not grade this draft: {analysis.refusal}
        </Typography>
      )}
      {analysis.failed && analysis.refusal === undefined && (
        <Typography variant="caption" color="warningText">The server could not grade this draft.</Typography>
      )}
      {note && <Typography variant="caption" color="textSecondary">{note}</Typography>}
    </Box>
  )
}

export function ProjectionFields({ value, typeMode, onChange, analysis, analysisNote }: ProjectionFieldsProps) {
  const registry = usePortTypes()
  const showType = typeMode !== 'hidden' || value.type !== undefined

  const toggleJsonText = (jsonText: boolean) => {
    const stringTerm = projectionScalars(registry).find((scalar) => scalar.toLowerCase() === 'string')
    const needsType = jsonText && showType && value.type === undefined && stringTerm !== undefined
    onChange({ ...value, jsonText, type: needsType ? stringTerm : value.type })
  }

  const pick = (suggestion: SampleSuggestion) => {
    onChange({
      path: suggestion.path,
      jsonText: suggestion.mode === 'jsonText',
      type: showType ? suggestion.type : value.type,
    })
  }

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1, mt: 1 }} data-testid="projection-fields">
      <TextField
        size="small" fullWidth label="Path" placeholder="$.value" value={value.path}
        onChange={(event) => { onChange({ ...value, path: event.target.value }) }}
        slotProps={{ htmlInput: { 'aria-label': 'Projection path', style: MONO } }}
      />
      <FormControlLabel
        control={<Switch size="small" checked={value.jsonText} onChange={(event) => { toggleJsonText(event.target.checked) }}
          slotProps={{ input: { 'aria-label': 'Read as JSON text' } }} />}
        label="Read as JSON text"
      />
      {showType && <TypePicker value={value.type} required={typeMode === 'required'} onChange={(type) => { onChange({ ...value, type }) }} />}
      <SampleAssist onPick={pick} />
      <Grading analysis={analysis} note={analysisNote} />
    </Box>
  )
}
