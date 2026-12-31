import { useEffect, useMemo, useRef, useState } from 'react'
import { useLocation } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useMutation, useQueryClient } from '@tanstack/react-query'

import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { BASIC_TILE_ANCHOR } from '../basicTileAnchor'
import { DeviceCategory, getCategoryName, normalizeDeviceCategory } from '../deviceCategory'
import { DeviceTile } from '../../home/DeviceTile'
import { isShownOnStart } from '../../home/basicDeviceVisibility'
import { capabilityLabel } from '../controls/sensorCapabilityTreatments'
import {
  asQuickAction,
  isStateLineEligible,
  isStorableTileKey,
  tileCapabilityEntries,
  type BasicTilePreferences,
} from '../../home/tileHeadline'

type Visibility = BasicTilePreferences['visibility']
type PresentsAs = NonNullable<BasicTilePreferences['presentsAs']>

interface Draft {
  quickAction: string
  firstReading: string
  secondReading: string
  visibility: Visibility
  presentsAs: PresentsAs
}

const AUTO = 'auto'
const NONE = 'none'

function toDraft(saved: BasicTilePreferences | null | undefined): Draft {
  const stateLine = saved?.stateLine ?? AUTO
  return {
    quickAction: saved?.quickAction ?? AUTO,
    firstReading: stateLine === AUTO ? AUTO : stateLine[0],
    secondReading: stateLine === AUTO ? '' : (stateLine[1] ?? ''),
    visibility: saved?.visibility ?? AUTO,
    presentsAs: saved?.presentsAs ?? AUTO,
  }
}

function toPreferences(draft: Draft, canPresentAsLight: boolean, canPresentAsOutlet: boolean): BasicTilePreferences {
  const stateLine =
    draft.firstReading === AUTO
      ? AUTO
      : draft.secondReading === ''
        ? [draft.firstReading]
        : [draft.firstReading, draft.secondReading]
  return { quickAction: draft.quickAction, stateLine, visibility: draft.visibility, presentsAs: presentable(draft.presentsAs, canPresentAsLight, canPresentAsOutlet) }
}

function presentable(presentsAs: PresentsAs, canPresentAsLight: boolean, canPresentAsOutlet: boolean): PresentsAs {
  if (presentsAs === 'light') return canPresentAsLight ? presentsAs : AUTO
  if (presentsAs === 'outlet') return canPresentAsOutlet ? presentsAs : AUTO
  return presentsAs
}

function storable(preferences: BasicTilePreferences): BasicTilePreferences | null {
  const automatic =
    preferences.quickAction === AUTO &&
    preferences.stateLine === AUTO &&
    preferences.visibility === AUTO &&
    (preferences.presentsAs ?? AUTO) === AUTO
  return automatic ? null : preferences
}

const sameDraft = (a: Draft, b: Draft) =>
  a.quickAction === b.quickAction &&
  a.firstReading === b.firstReading &&
  a.secondReading === b.secondReading &&
  a.visibility === b.visibility &&
  a.presentsAs === b.presentsAs

interface Option {
  value: string
  label: string
}

function withSaved(fixed: Option[], eligible: Option[], saved: string, present: ReadonlyMap<string, string>): Option[] {
  const known = [...fixed, ...eligible]
  if (known.some((option) => option.value === saved)) return known
  const label = present.has(saved)
    ? `${present.get(saved)} (not available for this setting)`
    : `${saved} (not on this device)`
  return [...known, { value: saved, label }]
}

function OptionField({
  label,
  value,
  options,
  disabled,
  onChange,
}: {
  label: string
  value: string
  options: Option[]
  disabled: boolean
  onChange: (value: string) => void
}) {
  return (
    <TextField
      select
      size="small"
      label={label}
      value={value}
      disabled={disabled}
      onChange={(event) => onChange(event.target.value)}
      slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}
      fullWidth
      sx={{ minWidth: 0 }}
    >
      {options.map((option) => (
        <option key={option.value} value={option.value}>
          {option.label}
        </option>
      ))}
    </TextField>
  )
}

export function BasicTileSection({ typed, canManage }: { typed: TypedDeviceDetail; canManage: boolean }) {
  const queryClient = useQueryClient()
  const { hash, key: navigationKey } = useLocation()
  const section = useRef<HTMLDivElement | null>(null)
  const saved = typed.basicTilePreferences ?? null
  const savedDraft = useMemo(() => toDraft(saved), [saved])
  const [edited, setEdited] = useState<Draft | null>(null)
  const [error, setError] = useState<string | null>(null)
  const draft = edited ?? savedDraft
  const category = normalizeDeviceCategory(typed.deviceType)
  const canPresentAsLight = category === DeviceCategory.Switch || category === DeviceCategory.Outlet
  const canPresentAsOutlet = category === DeviceCategory.Switch

  const entries = useMemo(
    () => tileCapabilityEntries({ availabilityDescriptor: typed.availabilityDescriptor, canonicalState: typed.canonicalState }),
    [typed.availabilityDescriptor, typed.canonicalState],
  )
  const actionOptions = useMemo(
    () => entries.filter((entry) => isStorableTileKey(entry.key) && asQuickAction(entry) !== null).map((entry) => ({ value: entry.key, label: capabilityLabel(entry) })),
    [entries],
  )
  const readingOptions = useMemo(
    () =>
      entries
        .filter((entry) => isStorableTileKey(entry.key) && isStateLineEligible(entry))
        .map((entry) => ({ value: entry.key, label: capabilityLabel(entry) })),
    [entries],
  )
  const presentKeys = useMemo(
    () => new Map(entries.map((entry) => [entry.key, capabilityLabel(entry)] as const)),
    [entries],
  )

  const mutation = useMutation({
    mutationFn: (preferences: BasicTilePreferences) => apiClient.logicalDevices.setBasicTile(typed.id, preferences),
    onSuccess: (_result, preferences) => {
      const stored = storable(preferences)
      queryClient.setQueryData<TypedDeviceDetail>(queryKeys.typedDevice(typed.id), (current) =>
        current === undefined ? current : { ...current, basicTilePreferences: stored },
      )
      queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
        current?.map((entry) => (entry.id === typed.id ? { ...entry, basicTilePreferences: stored } : entry)),
      )
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      setEdited(null)
      setError(null)
    },
    onError: (failure: Error) => setError(failure.message || 'The preferences could not be saved.'),
  })

  const dirty = !sameDraft(draft, savedDraft)
  const change = (patch: Partial<Draft>) => {
    setEdited({ ...draft, ...patch })
    setError(null)
  }
  const reset = () => {
    if (saved === null) {
      setEdited(null)
      setError(null)
      return
    }
    mutation.mutate({ quickAction: AUTO, stateLine: AUTO, visibility: AUTO, presentsAs: AUTO })
  }

  const preview = useMemo<TypedDeviceSummary>(
    () => ({ ...typed, basicTilePreferences: storable(toPreferences(draft, canPresentAsLight, canPresentAsOutlet)) }),
    [typed, draft, canPresentAsLight, canPresentAsOutlet],
  )
  const readOnly = !canManage || mutation.isPending

  useEffect(() => {
    if (hash === `#${BASIC_TILE_ANCHOR}`) section.current?.scrollIntoView?.()
  }, [hash, navigationKey])

  return (
    <Paper ref={section} id={BASIC_TILE_ANCHOR} elevation={1} sx={{ p: 3 }} component="section" aria-labelledby="basic-tile-heading">
      <Typography id="basic-tile-heading" variant="h6" sx={{ mb: 0.5 }}>Basic tile</Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
        How this device&apos;s tile looks on Start in Basic mode. The setting is shared by the whole household.
        {!canManage && ' You need the manage permission to change it.'}
      </Typography>

      <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 3, alignItems: 'flex-start' }}>
        <Stack spacing={2} sx={{ flex: '1 1 260px', minWidth: 0, maxWidth: { sm: 420 } }}>
          {canPresentAsLight && (
            <OptionField
              label="Shows as"
              value={presentable(draft.presentsAs, canPresentAsLight, canPresentAsOutlet)}
              options={[
                { value: AUTO, label: getCategoryName(typed.deviceType) },
                { value: 'light', label: getCategoryName(DeviceCategory.Light) },
                ...(category === DeviceCategory.Switch ? [{ value: 'outlet', label: getCategoryName(DeviceCategory.Outlet) }] : []),
              ]}
              disabled={readOnly}
              onChange={(presentsAs) => change({ presentsAs: presentsAs as PresentsAs })}
            />
          )}
          <OptionField
            label="Quick action"
            value={draft.quickAction}
            options={withSaved(
              [{ value: AUTO, label: 'Automatic' }, { value: NONE, label: 'None' }],
              actionOptions,
              draft.quickAction,
              presentKeys,
            )}
            disabled={readOnly}
            onChange={(quickAction) => change({ quickAction })}
          />
          <OptionField
            label="State line, first reading"
            value={draft.firstReading}
            options={withSaved([{ value: AUTO, label: 'Automatic' }], readingOptions, draft.firstReading, presentKeys)}
            disabled={readOnly}
            onChange={(firstReading) =>
              change({
                firstReading,
                secondReading: firstReading === AUTO || firstReading === draft.secondReading ? '' : draft.secondReading,
              })
            }
          />
          <OptionField
            label="State line, second reading"
            value={draft.secondReading}
            options={withSaved(
              [{ value: '', label: 'None' }],
              readingOptions.filter((option) => option.value !== draft.firstReading),
              draft.secondReading,
              presentKeys,
            )}
            disabled={readOnly || draft.firstReading === AUTO}
            onChange={(secondReading) => change({ secondReading })}
          />
          <OptionField
            label="Show on Start"
            value={draft.visibility}
            options={[
              { value: AUTO, label: 'Automatic' },
              { value: 'shown', label: 'Always shown' },
              { value: 'hidden', label: 'Hidden' },
            ]}
            disabled={readOnly}
            onChange={(visibility) => change({ visibility: visibility as Visibility })}
          />
          <Typography variant="caption" color="textSecondary">
            The state word (On, Off, Open, Heating) always comes first. Automatic shows what the device is for.
          </Typography>
        </Stack>

        <Box sx={{ flex: '0 0 auto', width: { xs: '100%', sm: '15rem' } }}>
          <Typography variant="subtitle2" sx={{ mb: 1 }}>Preview</Typography>
          <Box inert aria-hidden data-testid="basic-tile-preview" sx={{ pointerEvents: 'none' }}>
            <DeviceTile device={preview} onOpen={() => undefined} />
          </Box>
          {!isShownOnStart(preview) && (
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
              This tile is not shown on Start.
            </Typography>
          )}
        </Box>
      </Box>

      {error !== null && (
        <Alert severity="error" role="alert" sx={{ mt: 2 }}>{error}</Alert>
      )}

      {canManage && (
        <Stack direction="row" spacing={1} sx={{ mt: 2 }}>
          <Button
            variant="contained"
            disabled={!dirty || mutation.isPending}
            onClick={() => mutation.mutate(toPreferences(draft, canPresentAsLight, canPresentAsOutlet))}
          >
            Save
          </Button>
          <Button
            variant="outlined"
            disabled={mutation.isPending || (saved === null && !dirty)}
            onClick={reset}
          >
            Reset to default
          </Button>
        </Stack>
      )}
    </Paper>
  )
}
