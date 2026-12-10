import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Button from '@mui/material/Button'
import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { useOptimisticTokenSet } from './useOptimisticTokenSet'
import { sendableTokens, staleTokens, tokenChips } from './tokenSetPolicy'
import type { TypedVacuumDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  numberValue,
  formatCanonicalToken,
} from './capabilityRendering'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { formatNumber } from '../../../lib/formatNumber'
import { canonicalCapabilityCatalog } from '../../../contracts/generated/canonicalDevices'
import { areaDisplayName } from '../../../lib/fallbackNames'
import { AreaRenameButton, AreaRenameDialog } from '../components/AreaRenameButton'
import { useCanRenameAreas } from '../useCanRenameAreas'
import { useDeviceAreaLabels } from '../useDeviceAreaLabels'
import { VACUUM_CURRENT_AREA_KEY, VACUUM_SELECTED_AREAS_KEY } from '../areaNames'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalEnum,
  canonicalOpenEnum,
  canonicalTokenSet,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'

import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import PauseIcon from '@mui/icons-material/Pause'
import StopIcon from '@mui/icons-material/Stop'
import EditIcon from '@mui/icons-material/Edit'
import HomeIcon from '@mui/icons-material/Home'
import MyLocationIcon from '@mui/icons-material/MyLocation'
import BatteryFullIcon from '@mui/icons-material/BatteryFull'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'

interface VacuumDeviceControlProps {
  device: TypedVacuumDevice
  canControl?: boolean
  compact?: boolean
  areaNameEditing?: 'pencils' | 'edit-mode'
}

const VacuumCapabilityKeys = {
  activity: 'vacuum.activity',
  command: 'vacuum.command',
  fanSpeed: 'vacuum.fanSpeed',
  batteryLevel: 'vacuum.batteryLevel',
  selectedAreas: VACUUM_SELECTED_AREAS_KEY,
  currentArea: VACUUM_CURRENT_AREA_KEY,
} as const

function roomSlug(room: string): string {
  return room
    .normalize('NFD')
    .replace(/[̀-ͯ]/g, '')
    .replaceAll('ł', 'l')
    .replaceAll('Ł', 'L')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-|-$/g, '')
}

function buildRoomTestIds(rooms: readonly string[]): string[] {
  const used = new Map<string, number>()
  return rooms.map((room, index) => {
    const base = roomSlug(room) || `room-${index}`
    const seen = used.get(base) ?? 0
    used.set(base, seen + 1)
    return seen === 0 ? base : `${base}--${seen + 1}`
  })
}

type VacuumCommand = 'start' | 'pause' | 'stop' | 'return_to_base' | 'locate'

const CLEAN_METHOD_SEMANTICS = new Set(['vacuum', 'mop', 'vacuum_then_mop', 'deep_clean'])

function speedControlLabel(device: TypedVacuumDevice, declaredLabel: string | undefined): string {
  const catalogLabel = canonicalCapabilityCatalog.Vacuum.find((c) => c.key === VacuumCapabilityKeys.fanSpeed)?.label
  if (declaredLabel !== undefined && declaredLabel !== '' && declaredLabel !== catalogLabel) return declaredLabel
  const declared = device.availabilityDescriptor?.capabilities.find((c) => c.key === VacuumCapabilityKeys.fanSpeed)
  const options = declared !== undefined && 'options' in declared ? (declared.options ?? []) : []
  if (options.some((option) => option.semantics?.some((meaning) => CLEAN_METHOD_SEMANTICS.has(meaning)))) {
    return 'Cleaning mode'
  }
  return declaredLabel ?? 'Fan speed'
}

function activityLabel(activity: string | null): string {
  if (!activity) return 'Unknown'
  return formatCanonicalToken(activity)
}

export function VacuumDeviceControl({
  device,
  canControl = false,
  compact = false,
  areaNameEditing = 'pencils',
}: VacuumDeviceControlProps) {
  const { id: deviceId } = device

  const model = buildCapabilityModel(device)

  const activityEntry = getCapability(model, VacuumCapabilityKeys.activity)
  const commandEntry = getCapability(model, VacuumCapabilityKeys.command)
  const fanSpeedEntry = getCapability(model, VacuumCapabilityKeys.fanSpeed)
  const batteryEntry = getCapability(model, VacuumCapabilityKeys.batteryLevel)
  const selectedAreasEntry = getCapability(model, VacuumCapabilityKeys.selectedAreas)
  const currentAreaEntry = getCapability(model, VacuumCapabilityKeys.currentArea)

  const activity = activityEntry?.value?.kind === CapabilityKind.Enum ? activityEntry.value.text : null
  const fanSpeed = fanSpeedEntry?.value?.kind === CapabilityKind.OpenEnum ? fanSpeedEntry.value.text : null
  const availableSpeeds = fanSpeedEntry?.allowedTokens ?? null
  const battery = numberValue(batteryEntry)

  const offeredRooms = selectedAreasEntry?.allowedTokens ?? null
  const reportedRooms =
    selectedAreasEntry?.value?.kind === CapabilityKind.TokenSet ? (selectedAreasEntry.value.tokens ?? null) : null
  const currentArea =
    currentAreaEntry?.value?.kind === CapabilityKind.OpenEnum ? currentAreaEntry.value.text : null

  const { pending: pendingRooms, setPending: setPendingRooms } = useOptimisticTokenSet(reportedRooms)

  const selectedRooms = pendingRooms ?? reportedRooms ?? []
  const hasSelection = pendingRooms !== null || reportedRooms !== null

  const knownRooms = [...(reportedRooms ?? []), ...selectedRooms].filter(
    (room, index, all) => all.indexOf(room) === index,
  )

  const staleRooms = staleTokens(knownRooms, offeredRooms)
  const roomChips = tokenChips(knownRooms, offeredRooms)
  const roomTestIds = buildRoomTestIds(roomChips)

  const selectionUnsendable = selectedRooms.length > 0 && sendableTokens(selectedRooms, offeredRooms) === null

  const isWholeHome = hasSelection && selectedRooms.length === 0
  const counterText = [
    !hasSelection ? 'Not reported yet' : selectedRooms.length > 0 ? `${selectedRooms.length} of ${roomChips.length} selected` : '',
    pendingRooms !== null ? 'applying' : '',
  ]
    .filter((part) => part !== '')
    .join(' · ')

  const showFanSpeed = fanSpeedEntry !== undefined && availableSpeeds !== null && availableSpeeds.length > 0
  const showBattery = batteryEntry !== undefined && battery !== null
  const showRooms = selectedAreasEntry !== undefined && roomChips.length > 0

  const canCommand = canControl && (commandEntry?.controllable ?? false)
  const canSetFanSpeed = canControl && (fanSpeedEntry?.controllable ?? false)
  const canSelectRooms = canControl && (selectedAreasEntry?.controllable ?? false)

  const isCleaning = activity === 'cleaning'
  const isReturning = activity === 'returning'
  const isPaused = activity === 'paused'
  const isError = activity === 'error'
  const isDocked = activity === 'docked'

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const logicalDeviceId = commands.logicalDeviceId ?? deviceId
  const areaLabels = useDeviceAreaLabels(selectedAreasEntry !== undefined ? logicalDeviceId : null)
  const canRenameAreas = useCanRenameAreas()
  const [editingNames, setEditingNames] = useState(false)
  const [renamingArea, setRenamingArea] = useState<string | null>(null)
  const editMode = areaNameEditing === 'edit-mode' && canRenameAreas
  const areaName = (area: string) => areaDisplayName(area, roomChips, areaLabels)
  if (renamingArea !== null && !roomChips.includes(renamingArea)) setRenamingArea(null)
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Vacuum, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const isCommandPending = canonicalCommandMutation.isPending

  const sendCommand = (verb: VacuumCommand) => {
    if (!canCommand) return
    canonicalCommandMutation.mutate([canonicalEnum(VacuumCapabilityKeys.command, verb)])
  }

  const handleFanSpeedChange = (value: string) => {
    if (!canSetFanSpeed || value === '') return
    canonicalCommandMutation.mutate([canonicalOpenEnum(VacuumCapabilityKeys.fanSpeed, value)])
  }

  const sendRooms = (next: string[]) => {
    if (!canSelectRooms) return
    const sendable = sendableTokens(next, offeredRooms)
    if (sendable === null) return
    setPendingRooms(sendable)
    canonicalCommandMutation.mutate([canonicalTokenSet(VacuumCapabilityKeys.selectedAreas, sendable)], {
      onError: () => setPendingRooms(null),
    })
  }

  const toggleRoom = (room: string) => {
    const isSelected = selectedRooms.includes(room)
    sendRooms(
      isSelected
        ? selectedRooms.filter((r) => r !== room)
        : roomChips.filter((r) => r === room || selectedRooms.includes(r)),
    )
  }

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Box sx={{ opacity: isCleaning || isReturning ? 1 : 0.4, display: 'flex', alignItems: 'center', color: isError ? 'error.main' : isCleaning || isReturning ? 'primary.main' : 'text.disabled' }}>
          {getCategoryIcon('Vacuum', { fontSize: 'small' })}
        </Box>
        <Typography variant="body2" color={isError ? 'errorText' : 'textSecondary'}>
          {activityLabel(activity)}
          {showBattery ? ` · ${formatNumber(battery!, 'percent')}` : ''}
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'center' }}>
        <Stack direction="row" spacing={2} sx={{ alignItems: 'center' }}>
          <Box
            sx={{
              width: 48,
              height: 48,
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center',
              borderRadius: '50%',
              bgcolor: isError
                ? 'error.light'
                : isCleaning || isReturning
                  ? 'primary.light'
                  : 'action.disabledBackground',
              color: isError ? 'error.main' : isCleaning || isReturning ? 'primary.main' : 'text.disabled',
              transition: 'all 0.3s ease',
            }}
          >
            {getCategoryIcon('Vacuum', { fontSize: 'medium' })}
          </Box>
          <Box>
            <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
              {activityLabel(activity)}
            </Typography>
            <Typography variant="body2" color="textSecondary">
              {isDocked ? 'On dock' : isPaused ? 'Paused' : isCleaning ? 'Cleaning in progress' : isReturning ? 'Returning to dock' : 'Idle'}
            </Typography>
          </Box>
        </Stack>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
          {showBattery && (
            <Chip
              icon={<BatteryFullIcon />}
              label={formatNumber(battery!, 'percent')}
              size="small"
              variant="outlined"
              color={battery! <= 20 ? 'warning' : 'default'}
              data-testid="vacuum-battery-chip"
            />
          )}
          {isError && <Chip label="Error" size="small" color="error" variant="outlined" />}
        </Stack>
      </Stack>

      <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', gap: 1 }}>
        <Button
          variant="contained"
          startIcon={<PlayArrowIcon />}
          onClick={() => sendCommand('start')}
          disabled={!canCommand || isCommandPending}
          data-testid="vacuum-cmd-start"
        >
          Start
        </Button>
        <Button
          variant="outlined"
          startIcon={<PauseIcon />}
          onClick={() => sendCommand('pause')}
          disabled={!canCommand || isCommandPending}
          data-testid="vacuum-cmd-pause"
        >
          Pause
        </Button>
        <Button
          variant="outlined"
          startIcon={<StopIcon />}
          onClick={() => sendCommand('stop')}
          disabled={!canCommand || isCommandPending}
          data-testid="vacuum-cmd-stop"
        >
          Stop
        </Button>
        <Button
          variant="outlined"
          startIcon={<HomeIcon />}
          onClick={() => sendCommand('return_to_base')}
          disabled={!canCommand || isCommandPending}
          data-testid="vacuum-cmd-return"
        >
          Dock
        </Button>
        <Button
          variant="outlined"
          startIcon={<MyLocationIcon />}
          onClick={() => sendCommand('locate')}
          disabled={!canCommand || isCommandPending}
          data-testid="vacuum-cmd-locate"
        >
          Locate
        </Button>
      </Stack>

      {showFanSpeed && (
        <Box sx={{ px: 1 }}>
          <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
            {speedControlLabel(device, fanSpeedEntry?.label)}
          </Typography>
          <TextField
            select
            fullWidth
            size="small"
            value={fanSpeed ?? ''}
            onChange={(e) => handleFanSpeedChange(e.target.value)}
            disabled={!canSetFanSpeed || isCommandPending}
            data-testid="vacuum-fan-speed-select"
          >
            <MenuItem value="">
              <em>None</em>
            </MenuItem>
            {availableSpeeds!.map((s) => (
              <MenuItem key={s} value={s}>
                {formatOpenEnumLabel(s)}
              </MenuItem>
            ))}
          </TextField>
        </Box>
      )}

      {showRooms && (
        <Box sx={{ px: 1 }} data-testid="vacuum-rooms">
          <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', columnGap: 1, mb: 1 }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              {selectedAreasEntry?.label ?? 'Rooms'}
            </Typography>
            <Stack direction="row" sx={{ alignItems: 'center', gap: 1 }}>
              {counterText !== '' && (
                <Typography variant="body2" color="textSecondary" sx={{ whiteSpace: 'nowrap' }} data-testid="vacuum-rooms-counter">
                  {counterText}
                </Typography>
              )}
              {editMode && (
                <Button size="small" onClick={() => setEditingNames((on) => !on)} sx={{ whiteSpace: 'nowrap' }} data-testid="vacuum-rooms-edit-names">
                  {editingNames ? 'Done' : 'Edit names'}
                </Button>
              )}
            </Stack>
          </Stack>
          <Stack direction="row" sx={{ flexWrap: 'wrap', gap: 1 }}>
            <Chip
              component="button"
              type="button"
              label="Whole home"
              clickable
              onClick={() => {
                if (!isWholeHome) sendRooms([])
              }}
              disabled={!canSelectRooms || isCommandPending || (editingNames && editMode)}
              color={isWholeHome ? 'primary' : 'default'}
              variant={isWholeHome ? 'filled' : 'outlined'}
              aria-pressed={isWholeHome}
              data-testid="vacuum-rooms-whole-home"
            />
            {roomChips.map((room, index) => {
              const isSelected = selectedRooms.includes(room)
              const isStale = staleRooms.includes(room)
              const named = areaLabels[room] !== undefined
              const renaming = editingNames && editMode
              const renameProps = isStale
                ? named
                  ? { icon: <EditIcon />, 'aria-label': `Clear the name of ${areaName(room)}` }
                  : {}
                : { icon: <EditIcon />, 'aria-label': `Rename ${areaName(room)}` }
              return (
                <Box key={room} sx={{ display: 'inline-flex', alignItems: 'center', gap: 0.25 }}>
                  <Chip
                    component="button"
                    type="button"
                    label={areaName(room)}
                    clickable
                    onClick={() => (renaming ? setRenamingArea(room) : toggleRoom(room))}
                    disabled={renaming ? isStale && !named : !canSelectRooms || isCommandPending}
                    color={isSelected ? 'primary' : 'default'}
                    variant={isSelected ? 'filled' : 'outlined'}
                    {...(renaming ? renameProps : { 'aria-pressed': isSelected })}
                    data-testid={`vacuum-room-chip-${roomTestIds[index]}`}
                  />
                  {areaNameEditing === 'pencils' && (
                    <AreaRenameButton
                      logicalDeviceId={logicalDeviceId}
                      areaId={room}
                      currentName={areaName(room)}
                      hasLabel={named}
                      stale={isStale}
                    />
                  )}
                </Box>
              )
            })}
          </Stack>
          {renamingArea !== null && (
            <AreaRenameDialog
              logicalDeviceId={logicalDeviceId}
              areaId={renamingArea}
              hasLabel={areaLabels[renamingArea] !== undefined}
              initialName={areaLabels[renamingArea] ?? ''}
              clearOnly={staleRooms.includes(renamingArea)}
              onClose={() => setRenamingArea(null)}
            />
          )}
          {staleRooms.length > 0 && (
            <Typography
              variant="caption"
              color="warningText"
              sx={{ display: 'block', mt: 1 }}
              data-testid="vacuum-rooms-stale"
            >
              {`The device no longer offers ${staleRooms.map(areaName).join(', ')} — it is left out of every change we send.`}
              {selectionUnsendable ? ' A selection of only those rooms cannot be sent.' : ''}
            </Typography>
          )}
        </Box>
      )}

      {currentArea && isCleaning && (
        <Stack
          direction="row"
          spacing={1}
          sx={{ alignItems: 'center', px: 1 }}
          data-testid="vacuum-current-area"
        >
          <Box
            sx={{
              width: 6,
              height: 6,
              borderRadius: '50%',
              bgcolor: 'primary.main',
              animation: 'vacuumAreaPulse 1.8s ease-in-out infinite',
              '@keyframes vacuumAreaPulse': { '0%, 100%': { opacity: 1 }, '50%': { opacity: 0.3 } },
              '@media (prefers-reduced-motion: reduce)': { animation: 'none' },
            }}
          />
          <Typography variant="body2" color="textSecondary">
            {`Currently cleaning: ${areaName(currentArea)}`}
          </Typography>
        </Stack>
      )}
    </Stack>
  )
}
