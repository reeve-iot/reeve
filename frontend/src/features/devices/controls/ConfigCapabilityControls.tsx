import type React from 'react'
import type { ReactNode } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import IconButton from '@mui/material/IconButton'
import Slider from '@mui/material/Slider'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import ChildCareIcon from '@mui/icons-material/ChildCare'
import { useId, useState, type SyntheticEvent } from 'react'
import { useOptimisticTokenSet } from './useOptimisticTokenSet'
import { sendableTokens, tokenChips } from './tokenSetPolicy'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import {
  formatCanonicalNumber,
  formatCanonicalToken,
  formatCapabilityValue,
  hasNumberBounds,
  numberValue,
  textValue,
  toggleValue,
  type CapabilityModelEntry,
} from './capabilityRendering'
import { useServerSyncedState } from './useServerSyncedState'
import { formatNumber } from '../../../lib/formatNumber'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { NotSetSelect } from './NotSetSelect'
import { DecimalField } from '../../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'

const CHILD_LOCK_LOCKED = 'locked'
const CHILD_LOCK_UNLOCKED = 'unlocked'

const MAX_CHIP_GROUP_TOKENS = 4

function labelOf(entry: CapabilityModelEntry, fallback: string): string {
  return entry.label.trim() === '' ? fallback : entry.label
}

interface DisabledReasonProps {
  reason: string | null
  children: ReactNode
}

export function DisabledReason({ reason, children }: DisabledReasonProps) {
  return (
    <Tooltip title={reason ?? ''}>
      <span style={{ display: 'block' }}>{children}</span>
    </Tooltip>
  )
}

interface EnumSelectControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onChange: (token: string) => void
  fallbackLabel: string
  testId?: string
  disabledReason?: string | null
}

export function EnumSelectControl({
  entry,
  canControl,
  onChange,
  fallbackLabel,
  testId,
  disabledReason = null,
}: EnumSelectControlProps) {
  if (entry === undefined) return null

  const controllable = entry.controllable ?? true
  const tokens = entry.allowedTokens ?? []
  const current =
    entry.value?.kind === CapabilityKind.Enum || entry.value?.kind === CapabilityKind.OpenEnum
      ? (entry.value.text ?? '')
      : ''
  const isOpenEnum = entry.kind === CapabilityKind.OpenEnum

  const optionLabel = (token: string) => (isOpenEnum ? formatOpenEnumLabel(token) : formatCanonicalToken(token))
  const disabled = !canControl || !controllable || disabledReason !== null

  return (
    <Box>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {labelOf(entry, fallbackLabel)}
      </Typography>
      <DisabledReason reason={disabled ? disabledReason : null}>
        <NotSetSelect
          fullWidth
          size="small"
          value={current}
          options={tokens.map((token) => ({ value: token, label: optionLabel(token) }))}
          onChange={(e) => onChange(e.target.value)}
          disabled={disabled}
          sx={{ mt: 0.5 }}
          slotProps={{ htmlInput: { 'data-testid': testId ?? `capability-${entry.key}` } }}
        />
      </DisabledReason>
    </Box>
  )
}

const visuallyHiddenSx = {
  position: 'absolute',
  width: 1,
  height: 1,
  overflow: 'hidden',
  clip: 'rect(0 0 0 0)',
  whiteSpace: 'nowrap',
} as const

interface ToggleConfigControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onToggle: (currentValue: boolean) => void
  fallbackLabel: string
  testId?: string
  disabledReason?: string | null
  inline?: { icon: ReactNode }
}

interface ChildLockControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onChange: (token: string) => void
  testId: string
}

export function ChildLockControl({ entry, canControl, onChange, testId }: ChildLockControlProps) {
  if (entry === undefined) return null

  const controllable = entry.controllable ?? true
  const current = entry.value?.kind === CapabilityKind.Enum ? entry.value.text : null
  const isLocked = current === CHILD_LOCK_LOCKED
  const label = labelOf(entry, 'Child lock')

  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <ChildCareIcon fontSize="small" color="action" />
      <Typography variant="caption" sx={{ fontWeight: 600 }}>{label}</Typography>
      <Switch
        size="small"
        checked={isLocked}
        onChange={(e) => onChange(e.target.checked ? CHILD_LOCK_LOCKED : CHILD_LOCK_UNLOCKED)}
        disabled={!canControl || !controllable}
        slotProps={{
          input: {
            'aria-label': label,
            'data-testid': testId,
          } as React.ComponentPropsWithRef<'input'>,
        }}
      />
    </Box>
  )
}

export function ToggleConfigControl({
  entry,
  canControl,
  onToggle,
  fallbackLabel,
  testId,
  disabledReason = null,
  inline,
}: ToggleConfigControlProps) {
  const unknownId = useId()
  if (entry === undefined) return null

  const controllable = entry.controllable ?? true
  const reported = toggleValue(entry)
  const isOn = reported ?? false
  const label = labelOf(entry, fallbackLabel)
  const disabled = !canControl || !controllable || disabledReason !== null

  if (inline !== undefined) {
    return (
      <Tooltip describeChild title={disabledReason ?? (reported === null ? `${label}: unknown` : label)}>
        <Box component="span" sx={{ display: 'inline-flex', alignItems: 'center', color: 'text.secondary' }}>
          {inline.icon}
          {reported === null && (
            <>
              <Typography variant="caption" aria-hidden>?</Typography>
              <Box component="span" id={unknownId} sx={visuallyHiddenSx}>Unknown</Box>
            </>
          )}
          <Switch
            checked={isOn}
            onChange={() => onToggle(isOn)}
            disabled={disabled}
            size="small"
            slotProps={{
              input: {
                'aria-label': label,
                'aria-describedby': reported === null ? unknownId : undefined,
                'data-testid': testId ?? `capability-${entry.key}`,
              } as React.ComponentPropsWithRef<'input'>,
            }}
          />
        </Box>
      </Tooltip>
    )
  }

  return (
    <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 1 }}>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {label}
      </Typography>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
        {reported === null && (
          <Typography id={unknownId} variant="caption" color="textSecondary">Unknown</Typography>
        )}
        <DisabledReason reason={disabled ? disabledReason : null}>
          <Switch
            checked={isOn}
            onChange={() => onToggle(isOn)}
            disabled={disabled}
            size="small"
            slotProps={{
              input: {
                'aria-label': label,
                'aria-describedby': reported === null ? unknownId : undefined,
                'data-testid': testId ?? `capability-${entry.key}`,
              } as React.ComponentPropsWithRef<'input'>,
            }}
          />
        </DisabledReason>
      </Stack>
    </Box>
  )
}

interface NumberSliderControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onCommit: (value: number) => void
  fallbackLabel: string
  testId?: string
  disabledReason?: string | null
  isSettling?: boolean
}

export function NumberSliderControl({
  entry,
  canControl,
  onCommit,
  fallbackLabel,
  testId,
  disabledReason = null,
  isSettling = false,
}: NumberSliderControlProps) {
  const bounded = hasNumberBounds(entry)
  const reported = numberValue(entry)
  const [dragging, setDragging] = useState(false)
  const [local, setLocal] = useServerSyncedState(reported, entry?.min ?? 0, dragging || isSettling)
  const [draft, setDraft] = useState<number | null | undefined>(undefined)
  const draftGuard = useDecimalGuard()

  if (entry === undefined) return null

  const controllable = entry.controllable ?? true
  const label = labelOf(entry, fallbackLabel)
  const disabled = !canControl || !controllable || disabledReason !== null
  const id = testId ?? `capability-${entry.key}`
  const readout = reported === null ? '—' : formatCanonicalNumber(local, entry.unit)

  const header = (
    <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'baseline' }}>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {label}
      </Typography>
      <Typography variant="body2" color="textSecondary" data-testid={`${id}-value`}>{readout}</Typography>
    </Stack>
  )

  if (!bounded) {
    const value = draft === undefined ? reported : draft
    const commitDraft = () => {
      if (draft === undefined || draft === null || Number.isNaN(draft) || draftGuard.blocked) return
      onCommit(draft)
      setDraft(undefined)
    }
    return (
      <Box>
        {header}
        <DisabledReason reason={disabled ? disabledReason : null}>
          <DecimalGuardContext value={draftGuard.registry}>
            <DecimalField
              size="small"
              fullWidth
              value={value}
              onChange={setDraft}
              onBlur={commitDraft}
              onKeyDown={(e) => { if (e.key === 'Enter') commitDraft() }}
              disabled={disabled}
              min={entry.min}
              max={entry.max}
              step={entry.step}
              slotProps={{ htmlInput: { 'aria-label': label, 'data-testid': id } }}
            />
          </DecimalGuardContext>
        </DisabledReason>
      </Box>
    )
  }

  return (
    <Box>
      {header}
      <DisabledReason reason={disabled ? disabledReason : null}>
        <Slider
          value={local}
          min={entry.min ?? 0}
          max={entry.max ?? 100}
          step={entry.step ?? undefined}
          onChange={(_, v) => { setDragging(true); setLocal(Array.isArray(v) ? v[0] : v) }}
          onChangeCommitted={(_: Event | SyntheticEvent, v: number | number[]) => {
            setDragging(false)
            if (disabled) return
            onCommit(Array.isArray(v) ? v[0] : v)
          }}
          disabled={disabled}
          valueLabelDisplay="auto"
          valueLabelFormat={(v) => formatNumber(v, entry.unit)}
          aria-label={label}
          data-testid={id}
        />
      </DisabledReason>
    </Box>
  )
}

interface EnumChipGroupControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onChange: (token: string) => void
  fallbackLabel: string
  disabledReason?: string | null
}

export function EnumChipGroupControl({
  entry,
  canControl,
  onChange,
  fallbackLabel,
  disabledReason = null,
}: EnumChipGroupControlProps) {
  if (entry === undefined) return null

  const tokens = entry.allowedTokens ?? []
  if (tokens.length > MAX_CHIP_GROUP_TOKENS) {
    return (
      <EnumSelectControl
        entry={entry}
        canControl={canControl}
        onChange={onChange}
        fallbackLabel={fallbackLabel}
        disabledReason={disabledReason}
      />
    )
  }

  const controllable = entry.controllable ?? true
  const current = textValue(entry) ?? (entry.value?.kind === CapabilityKind.Enum ? entry.value.text : null)
  const label = labelOf(entry, fallbackLabel)
  const disabled = !canControl || !controllable || disabledReason !== null
  const isOpenEnum = entry.kind === CapabilityKind.OpenEnum

  return (
    <Box>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {label}
      </Typography>
      <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1, mt: 0.5 }} data-testid={`capability-${entry.key}`}>
        {tokens.map((token) => {
          const selected = current === token
          return (
            <Chip
              key={token}
              label={isOpenEnum ? formatOpenEnumLabel(token) : formatCanonicalToken(token)}
              onClick={() => onChange(token)}
              color={selected ? 'primary' : 'default'}
              variant={selected ? 'filled' : 'outlined'}
              disabled={disabled}
              aria-pressed={selected}
              sx={selected && disabled ? {
                '&.Mui-disabled': { opacity: 1, backgroundColor: 'primary.main', color: 'primary.contrastText' },
              } : undefined}
            />
          )
        })}
      </Box>
    </Box>
  )
}

interface MuteVolumeRowProps {
  mutedEntry: CapabilityModelEntry | undefined
  volumeEntry: CapabilityModelEntry | undefined
  canControl: boolean
  onToggleMute: (currentValue: boolean) => void
  onVolumeCommit: (value: number) => void
  icon: ReactNode
  mutedIcon: ReactNode
  fallbackLabel: string
}

export function MuteVolumeRow({
  mutedEntry,
  volumeEntry,
  canControl,
  onToggleMute,
  onVolumeCommit,
  icon,
  mutedIcon,
  fallbackLabel,
}: MuteVolumeRowProps) {
  if (mutedEntry === undefined && volumeEntry === undefined) return null

  const isMuted = toggleValue(mutedEntry) ?? false
  const muteControllable = mutedEntry !== undefined && (mutedEntry.controllable ?? true)
  const volumeControllable = volumeEntry !== undefined && (volumeEntry.controllable ?? true)
  const muteLabel = fallbackLabel

  return (
    <Stack spacing={1}>
      {(muteControllable || volumeControllable) && (
        <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center' }}>
          {mutedEntry !== undefined && muteControllable && (
            <Tooltip title={isMuted ? `Unmute ${muteLabel}` : `Mute ${muteLabel}`}>
              <span>
                <IconButton
                  size="small"
                  onClick={() => onToggleMute(isMuted)}
                  disabled={!canControl}
                  aria-label={isMuted ? `Unmute ${muteLabel}` : `Mute ${muteLabel}`}
                  data-testid={`capability-${mutedEntry.key}`}
                >
                  {isMuted ? mutedIcon : icon}
                </IconButton>
              </span>
            </Tooltip>
          )}
          {volumeControllable && (
            <Box sx={{ flex: 1, minWidth: 0 }}>
              <NumberSliderControl
                entry={volumeEntry}
                canControl={canControl}
                onCommit={onVolumeCommit}
                fallbackLabel={fallbackLabel}
                disabledReason={isMuted && muteControllable ? `${muteLabel} is muted` : null}
              />
            </Box>
          )}
        </Stack>
      )}
      {mutedEntry !== undefined && !muteControllable && (
        <ReadOnlyCapabilityRow entry={mutedEntry} fallbackLabel={fallbackLabel} trueLabel="Muted" falseLabel="Unmuted" />
      )}
      {volumeEntry !== undefined && !volumeControllable && (
        <ReadOnlyCapabilityRow entry={volumeEntry} fallbackLabel={fallbackLabel} />
      )}
    </Stack>
  )
}

interface TextConfigControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onCommit: (value: string) => void
  fallbackLabel: string
  disabledReason?: string | null
}

export function TextConfigControl({
  entry,
  canControl,
  onCommit,
  fallbackLabel,
  disabledReason = null,
}: TextConfigControlProps) {
  const [draft, setDraft] = useState<string | null>(null)

  if (entry === undefined) return null

  const controllable = entry.controllable ?? true
  const disabled = !canControl || !controllable || disabledReason !== null
  const reported = textValue(entry) ?? ''
  const value = draft ?? reported
  const commitDraft = () => {
    if (draft === null || draft === reported) return
    onCommit(draft)
    setDraft(null)
  }

  return (
    <Box>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {labelOf(entry, fallbackLabel)}
      </Typography>
      <DisabledReason reason={disabled ? disabledReason : null}>
        <TextField
          size="small"
          fullWidth
          value={value}
          onChange={(e) => setDraft(e.target.value)}
          onBlur={commitDraft}
          onKeyDown={(e) => { if (e.key === 'Enter') commitDraft() }}
          disabled={disabled}
          sx={{ mt: 0.5 }}
          slotProps={{ htmlInput: { 'aria-label': labelOf(entry, fallbackLabel), 'data-testid': `capability-${entry.key}` } }}
        />
      </DisabledReason>
    </Box>
  )
}

interface ReadOnlyCapabilityRowProps {
  entry: CapabilityModelEntry | undefined
  fallbackLabel: string
  trueLabel?: string
  falseLabel?: string
}

interface TokenSetChipsControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onChange: (tokens: string[], options?: { onError?: () => void }) => void
  fallbackLabel: string
  disabledReason?: string | null
}

export function TokenSetChipsControl({
  entry,
  canControl,
  onChange,
  fallbackLabel,
  disabledReason = null,
}: TokenSetChipsControlProps) {
  const reported = entry?.value?.kind === CapabilityKind.TokenSet ? (entry.value.tokens ?? null) : null
  const { pending, setPending } = useOptimisticTokenSet(reported)

  if (entry === undefined) return null

  const offered = entry.allowedTokens ?? null
  const chosen = pending ?? reported ?? []
  const options = tokenChips(chosen, offered)
  const disabled = !canControl || disabledReason !== null

  const send = (next: string[]) => {
    const sendable = sendableTokens(next, offered)
    if (sendable === null) return
    setPending(sendable)
    onChange(sendable, { onError: () => setPending(null) })
  }

  return (
    <Stack spacing={0.5}>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {labelOf(entry, fallbackLabel)}
      </Typography>
      <Stack direction="row" sx={{ flexWrap: 'wrap', gap: 0.75 }}>
        {options.map((token) => {
          const isSelected = chosen.includes(token)
          return (
            <Chip
              key={token}
              component="button"
              type="button"
              clickable
              label={token}
              size="small"
              disabled={disabled}
              color={isSelected ? 'primary' : 'default'}
              variant={isSelected ? 'filled' : 'outlined'}
              aria-pressed={isSelected}
              onClick={() =>
                send(
                  isSelected
                    ? chosen.filter((t) => t !== token)
                    : options.filter((t) => t === token || chosen.includes(t)),
                )
              }
            />
          )
        })}
      </Stack>
    </Stack>
  )
}

export function ReadOnlyCapabilityRow({
  entry,
  fallbackLabel,
  trueLabel = 'On',
  falseLabel = 'Off',
}: ReadOnlyCapabilityRowProps) {
  if (entry === undefined) return null

  return (
    <Stack direction="row" spacing={1} sx={{ justifyContent: 'space-between', alignItems: 'baseline' }}>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {labelOf(entry, fallbackLabel)}
      </Typography>
      <Typography variant="body2" sx={{ fontWeight: 600 }} data-testid={`capability-${entry.key}-value`}>
        {formatCapabilityValue(entry, trueLabel, falseLabel)}
      </Typography>
    </Stack>
  )
}
