import React from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { ChannelRenameButton } from '../components/ChannelRenameButton'
import { useMutation } from '@tanstack/react-query'
import type { TypedSwitchDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  getCanonicalChannels,
  describeChannelLabels,
  toggleValue,
} from './capabilityRendering'
import {
  CanonicalDeviceType,
  canonicalEnum,
  canonicalOpenEnum,
  canonicalToggle,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { getCategoryIcon } from '../deviceCategory'
import { ChildLockControl, EnumSelectControl } from './ConfigCapabilityControls'
import { DrawerSettings } from './DrawerSettings'
import { ON_LABEL, OFF_LABEL } from '../basic/deviceStateWords'
import { useDrawerPresentation } from './drawerPresentation'
import { useCommandErrorMeta } from './commandErrorCopy'
import { toneKnob, toneTint } from '../../ui/tone'

interface SwitchDeviceControlProps {
  device: TypedSwitchDevice
  canControl: boolean
  compact?: boolean
}

const SwitchCapabilityKeys = {
  channels: 'switch.channels',
  backlight: 'switch.backlight',
  powerOnBehavior: 'switch.powerOnBehavior',
  childLock: 'switch.childLock',
  indicatorMode: 'switch.indicatorMode',
} as const

function readSwitchView(device: TypedSwitchDevice) {
  const model = buildCapabilityModel(device)

  const channelsEntry = getCapability(model, SwitchCapabilityKeys.channels)
  const backlightEntry = getCapability(model, SwitchCapabilityKeys.backlight)
  const powerOnEntry = getCapability(model, SwitchCapabilityKeys.powerOnBehavior)
  const childLockEntry = getCapability(model, SwitchCapabilityKeys.childLock)
  const indicatorModeEntry = getCapability(model, SwitchCapabilityKeys.indicatorMode)

  const rawChannels = getCanonicalChannels(channelsEntry, device.canonicalState)
  const channelLabels = describeChannelLabels(rawChannels)
  const channels = rawChannels.map((channel, position) => ({ ...channel, label: channelLabels[position].label, isFallback: channelLabels[position].isFallback }))

  return {
    channelsEntry,
    backlightEntry,
    powerOnEntry,
    childLockEntry,
    indicatorModeEntry,
    configCount: [backlightEntry, powerOnEntry, childLockEntry, indicatorModeEntry].filter((entry) => entry !== undefined).length,
    showChannels: channelsEntry !== undefined,
    channels,
    showBacklight: backlightEntry !== undefined,
    backlightIsOn: toggleValue(backlightEntry) ?? false,
    backlightLabel: backlightEntry?.label || 'Backlight',
    backlightControllable: backlightEntry?.controllable ?? true,
  }
}

type SwitchMutation = { mutate: (values: DeviceCommandValue[]) => void }

function createSwitchHandlers(canControl: boolean, mutation: SwitchMutation) {
  return {
    handleChannelToggle(channelIndex: number, currentValue: boolean) {
      if (!canControl) return
      mutation.mutate([canonicalToggle(`${SwitchCapabilityKeys.channels}[${channelIndex}].isOn`, !currentValue)])
    },
    handleToggleBacklight(currentValue: boolean) {
      if (!canControl) return
      mutation.mutate([canonicalToggle(SwitchCapabilityKeys.backlight, !currentValue)])
    },
    handlePowerOnBehaviorChange(value: string) {
      if (!canControl) return
      mutation.mutate([canonicalEnum(SwitchCapabilityKeys.powerOnBehavior, value)])
    },
    handleChildLockChange(token: string) {
      if (!canControl) return
      mutation.mutate([canonicalEnum(SwitchCapabilityKeys.childLock, token)])
    },
    handleIndicatorModeChange(option: string) {
      if (!canControl) return
      mutation.mutate([canonicalOpenEnum(SwitchCapabilityKeys.indicatorMode, option)])
    },
  }
}

function useSwitchControl(device: TypedSwitchDevice, canControl: boolean) {
  const { id: deviceId } = device
  const inDrawer = useDrawerPresentation() !== null

  const view = readSwitchView(device)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, {
        deviceType: CanonicalDeviceType.Switch,
        values,
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  return {
    ...view,
    ...createSwitchHandlers(canControl, canonicalCommandMutation),
    device,
    deviceId,
    canControl,
    inDrawer,
    singleUnnamedInDrawer: inDrawer && view.channels.length === 1 && view.channels[0].isFallback,
  }
}

type SwitchContext = ReturnType<typeof useSwitchControl>
type SwitchChannel = SwitchContext['channels'][number]

function isSoleFallbackChannel(c: SwitchContext, channel: SwitchChannel): boolean {
  return channel.isFallback && c.channels.length === 1
}

function channelTitleText(c: SwitchContext, channel: SwitchChannel): string {
  if (!isSoleFallbackChannel(c, channel)) return channel.label
  if (c.singleUnnamedInDrawer) return channel.isOn ? 'On' : 'Off'
  return c.device.friendlyName ?? 'Power'
}

function renderCompactChannel(c: SwitchContext, channel: SwitchChannel) {
  const { canControl, handleChannelToggle } = c
  return (
    <Box key={channel.index} sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
      <Box
        sx={{
          width: 32,
          height: 18,
          borderRadius: 9,
          bgcolor: channel.isOn ? 'success.main' : 'action.disabled',
          display: 'flex',
          alignItems: 'center',
          px: 0.5,
          cursor: canControl && channel.controllable ? 'pointer' : 'default',
          transition: 'background-color 0.2s',
        }}
        onClick={() => { if (channel.controllable) handleChannelToggle(channel.index, channel.isOn) }}
      >
        <Box
          sx={{
            width: 12,
            height: 12,
            borderRadius: '50%',
            bgcolor: channel.isOn ? toneKnob('success') : 'white',
            ml: channel.isOn ? 'auto' : 0,
            transition: 'margin 0.2s',
          }}
        />
      </Box>
      {isSoleFallbackChannel(c, channel) ? null : (
        <Typography variant="caption" color="textSecondary">{channel.label}</Typography>
      )}
    </Box>
  )
}

function renderCompactBacklight(c: SwitchContext) {
  const { backlightControllable, backlightIsOn, backlightLabel, canControl, handleToggleBacklight, showBacklight } = c
  if (!showBacklight) return null
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }} title={backlightLabel}>
      <Box
        sx={{
          width: 22,
          height: 12,
          borderRadius: 6,
          bgcolor: backlightIsOn ? 'warning.main' : 'action.disabled',
          display: 'flex',
          alignItems: 'center',
          px: 0.25,
          cursor: canControl && backlightControllable ? 'pointer' : 'default',
          transition: 'background-color 0.2s',
        }}
        onClick={() => { if (backlightControllable) handleToggleBacklight(backlightIsOn) }}
      >
        <Box
          sx={{
            width: 8,
            height: 8,
            borderRadius: '50%',
            bgcolor: backlightIsOn ? toneKnob('warning') : 'white',
            ml: backlightIsOn ? 'auto' : 0,
            transition: 'margin 0.2s',
          }}
        />
      </Box>
      <Typography variant="caption" color="textSecondary" noWrap sx={{ fontSize: '0.6rem', maxWidth: 72 }}>{backlightLabel}</Typography>
    </Box>
  )
}

function renderBacklightSetting(c: SwitchContext) {
  const { backlightControllable, backlightEntry, backlightIsOn, canControl, handleToggleBacklight, showBacklight } = c
  if (!showBacklight) return null
  return (
    <Box>
      <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
        {backlightEntry?.label ?? 'Backlight'}
      </Typography>
      <Box
        sx={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          mt: 0.5,
          p: 1,
          borderRadius: 1.5,
          bgcolor: (theme) =>
            backlightIsOn ? toneTint(theme, 'warning', 'panel') : theme.vars.palette.surface.inset,
          border: '1px solid',
          borderColor: (theme) =>
            backlightIsOn ? toneTint(theme, 'warning', 'panelBorder') : theme.vars.palette.divider,
        }}
      >
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          {getCategoryIcon('Light', { sx: { fontSize: '1rem', color: backlightIsOn ? 'warning.main' : 'text.disabled' } })}
          <Typography variant="caption" color={backlightIsOn ? 'warningText' : 'textSecondary'} sx={{ fontWeight: 600 }}>
            {backlightEntry?.label ?? 'Backlight'}
          </Typography>
        </Box>
        <Switch
          checked={backlightIsOn}
          onChange={() => handleToggleBacklight(backlightIsOn)}
          disabled={!canControl || !backlightControllable}
          color="warning"
          size="small"
          data-testid="device-toggle-switch-backlight"
          slotProps={{
            input: {
              'aria-label': backlightEntry?.label ?? 'Backlight',
            } as React.ComponentPropsWithRef<'input'>
          }}
        />
      </Box>
    </Box>
  )
}

function renderCompact(c: SwitchContext) {
  const { showChannels, channels } = c
  return (
    <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1, alignItems: 'center' }}>
      {showChannels && channels.map((channel) => renderCompactChannel(c, channel))}
      {renderCompactBacklight(c)}
    </Box>
  )
}

function renderChannelTitle(c: SwitchContext, channel: SwitchChannel) {
  const { device, deviceId, channels, singleUnnamedInDrawer } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5, minWidth: 0 }}>
      <Typography
        noWrap
        title={channel.isFallback && channels.length === 1 ? (device.friendlyName ?? 'Power') : channel.label}
        variant={singleUnnamedInDrawer ? 'h5' : 'body2'}
        sx={{ fontWeight: singleUnnamedInDrawer ? 700 : 600 }}
        data-testid={singleUnnamedInDrawer ? 'device-state-text' : undefined}
      >
        {channelTitleText(c, channel)}
      </Typography>
      {isSoleFallbackChannel(c, channel) ? null : (
        <ChannelRenameButton
          deviceId={deviceId}
          channelKey={`${SwitchCapabilityKeys.channels}[${channel.index}].isOn`}
          currentName={channel.label}
          isFallback={channel.isFallback}
        />
      )}
    </Box>
  )
}

function renderChannelRow(c: SwitchContext, channel: SwitchChannel) {
  const { device, canControl, singleUnnamedInDrawer, handleChannelToggle } = c
  return (
    <Box
      key={channel.index}
      sx={{
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'space-between',
        p: 1.5,
        borderRadius: 2,
        bgcolor: channel.isOn ? 'rgba(102, 187, 106, 0.08)' : 'surface.inset',
        border: '1px solid',
        borderColor: channel.isOn ? 'rgba(102, 187, 106, 0.3)' : 'divider',
        transition: 'all 0.2s',
      }}
    >
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, minWidth: 0 }}>
        <Box
          sx={{
            width: 44,
            flexShrink: 0,
            height: 44,
            borderRadius: 2,
            bgcolor: channel.isOn ? 'success.main' : 'divider',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            transition: 'background-color 0.2s',
          }}
        >
          {getCategoryIcon('Switch', { sx: { fontSize: '1.2rem', color: channel.isOn ? 'success.contrastText' : 'text.disabled' } })}
        </Box>
        <Box sx={{ minWidth: 0 }}>
          {renderChannelTitle(c, channel)}
          {!singleUnnamedInDrawer && (
            <Typography variant="caption" color={channel.isOn ? 'successText' : 'textSecondary'} data-testid="device-state-text">
              {channel.isOn ? ON_LABEL : OFF_LABEL}
            </Typography>
          )}
        </Box>
      </Box>
      <Switch
        checked={channel.isOn}
        onChange={() => handleChannelToggle(channel.index, channel.isOn)}
        disabled={!canControl || !channel.controllable}
        color="success"
        size="medium"
        data-testid="device-toggle-switch"
        slotProps={{
          input: {
            'aria-label': isSoleFallbackChannel(c, channel)
              ? `Toggle ${device.friendlyName ?? 'Power'}`
              : `Toggle ${channel.label}`,
            'data-testid': 'device-toggle-input',
            role: 'switch',
          } as React.ComponentPropsWithRef<'input'>
        }}
      />
    </Box>
  )
}

function renderChannels(c: SwitchContext) {
  const { showChannels, singleUnnamedInDrawer, channelsEntry, channels } = c
  if (!showChannels) return null
  return (
    <Box>
      {!singleUnnamedInDrawer && (
        <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
          {channelsEntry?.label ?? 'Channels'}
        </Typography>
      )}
      <Stack spacing={1} sx={{ mt: 0.5 }}>
        {channels.map((channel) => renderChannelRow(c, channel))}
      </Stack>
    </Box>
  )
}

function renderConfigSettings(c: SwitchContext) {
  const {
    configCount,
    canControl,
    powerOnEntry,
    childLockEntry,
    indicatorModeEntry,
    handlePowerOnBehaviorChange,
    handleChildLockChange,
    handleIndicatorModeChange,
  } = c
  return (
    <DrawerSettings count={configCount}>
      {renderBacklightSetting(c)}

      <EnumSelectControl
        entry={powerOnEntry}
        canControl={canControl}
        onChange={handlePowerOnBehaviorChange}
        fallbackLabel="Power on behavior"
        testId="power-on-behavior-select"
      />

      <ChildLockControl
        entry={childLockEntry}
        canControl={canControl}
        onChange={handleChildLockChange}
        testId="child-lock-toggle"
      />
      <EnumSelectControl
        entry={indicatorModeEntry}
        canControl={canControl}
        onChange={handleIndicatorModeChange}
        fallbackLabel="Indicator mode"
        testId="indicator-mode-select"
      />
    </DrawerSettings>
  )
}

export function SwitchDeviceControl({
  device,
  canControl,
  compact = false,
}: SwitchDeviceControlProps) {
  const context = useSwitchControl(device, canControl)

  if (compact) return renderCompact(context)

  const { showChannels, channels } = context
  return (
    <Stack spacing={2}>
      {renderChannels(context)}

      {renderConfigSettings(context)}

      {showChannels && channels.length === 0 && (
        <Typography variant="body2" color="textSecondary">
          No controllable channels found for this switch.
        </Typography>
      )}
    </Stack>
  )
}
