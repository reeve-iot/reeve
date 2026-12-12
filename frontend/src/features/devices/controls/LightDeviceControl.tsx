import React from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Slider from '@mui/material/Slider'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import type { Theme } from '@mui/material/styles'
import TextField from '@mui/material/TextField'
import { useMutation } from '@tanstack/react-query'
import type { TypedLightDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildLightCapabilityModel,
  getCapability,
  isControllable,
  numberSetting,
  toggleValue,
  colorValue,
  textValue,
  LightCapabilityKeys,
} from './capabilityRendering'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { useServerSyncedState } from './useServerSyncedState'
import { formatNumber } from '../../../lib/formatNumber'
import {
  CanonicalDeviceType,
  canonicalToggle,
  canonicalNumber,
  canonicalOpenEnum,
  canonicalColor,
  type CanonicalColorSpace,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { CanonicalColorModel } from '../../../contracts/generated/devices'
import { hexToRgb, rgbToHex, hsToRgb, rgbToHs } from './colorSpaces'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'
import { useDrawerPresentation } from './drawerPresentation'
import { LAMP_GLYPH_INK, lampDiscFill } from './lampDisc'
import { DrawerSettings } from './DrawerSettings'
import { NotSetSelect } from './NotSetSelect'
import { OFF_LABEL, ON_LABEL } from '../basic/deviceStateWords'

const WHITE_MODE_TOKENS = new Set(['color_temp', 'white'])

const HUE_SATURATION_TOKEN = 'hs'

const COLOR_COMMIT_DEBOUNCE_MS = 200

interface LightDeviceControlProps {
  device: TypedLightDevice
  canControl: boolean
  compact?: boolean
}

const bulbGlyphSx = (isOn: boolean, fontSize: string) => (theme: Theme) => ({
  fontSize,
  color: isOn ? LAMP_GLYPH_INK.light : 'text.disabled',
  ...(isOn && theme.applyStyles('dark', { color: LAMP_GLYPH_INK.dark })),
})

type CommandMutation = { mutate: (values: DeviceCommandValue[]) => void }

type SliderCommit = (_: Event | React.SyntheticEvent, value: number | number[]) => void

function deriveLightView(device: TypedLightDevice, canControl: boolean) {
  const model = buildLightCapabilityModel(device)

  const isOnEntry = getCapability(model, LightCapabilityKeys.isOn)
  const brightnessEntry = getCapability(model, LightCapabilityKeys.brightness)
  const colorTempEntry = getCapability(model, LightCapabilityKeys.colorTemperature)
  const colorEntry = getCapability(model, LightCapabilityKeys.color)
  const effectEntry = getCapability(model, LightCapabilityKeys.effect)
  const transitionEntry = getCapability(model, LightCapabilityKeys.transition)
  const colorModeEntry = getCapability(model, LightCapabilityKeys.colorMode)
  const effectSpeedEntry = getCapability(model, LightCapabilityKeys.effectSpeed)
  const musicModeEntry = getCapability(model, LightCapabilityKeys.musicMode)
  const musicEffectEntry = getCapability(model, LightCapabilityKeys.musicEffect)

  const brightnessSetting = numberSetting(brightnessEntry, canControl, { min: 0, max: 100, unit: '%' })
  const colorTempSetting = numberSetting(colorTempEntry, canControl, { min: 2000, max: 6500, unit: 'K' })
  const transitionSetting = numberSetting(transitionEntry, canControl, { min: 0, max: 300, step: 0.5, unit: 's' })
  const effectSpeedSetting = numberSetting(effectSpeedEntry, canControl, { min: 0, max: 100, step: 1, unit: '%' })

  const colorMode = textValue(colorModeEntry)
  const canonicalColorState = colorValue(colorEntry)
  const canColor = isControllable(canControl, colorEntry)
  const advertisedColorModes = colorModeEntry?.allowedTokens ?? null
  const showColor = colorEntry !== undefined
  const showHueSaturation =
    showColor && canColor && (advertisedColorModes?.includes(HUE_SATURATION_TOKEN) ?? false)
  const isWhiteMode = colorMode !== null && WHITE_MODE_TOKENS.has(colorMode)

  const availableEffects = effectEntry?.allowedTokens ?? null
  const musicEffects = musicEffectEntry?.allowedTokens ?? null
  const showEffectSelect = effectEntry !== undefined && availableEffects !== null && availableEffects.length > 0
  const showMusicEffect = musicEffects !== null && musicEffects.length > 0
  const showEffectSpeed = effectSpeedEntry !== undefined
  const showTransition = transitionEntry !== undefined

  return {
    isOnEntry,
    brightnessEntry,
    colorTempEntry,
    colorEntry,
    effectEntry,
    transitionEntry,
    colorModeEntry,
    effectSpeedEntry,
    musicModeEntry,
    musicEffectEntry,
    showBrightness: brightnessEntry !== undefined,
    showColorTemp: colorTempEntry !== undefined,
    showColor,
    showTransition,
    showColorMode: colorModeEntry !== undefined,
    showEffectSpeed,
    showEffectSelect,
    showMusicEffect,
    showHueSaturation,
    isOn: toggleValue(isOnEntry) ?? false,
    canToggle: isControllable(canControl, isOnEntry),
    canBrightness: brightnessSetting.can,
    canColorTemp: colorTempSetting.can,
    canColor,
    canTransition: transitionSetting.can,
    canEffectSpeed: effectSpeedSetting.can,
    canEffect: isControllable(canControl, effectEntry),
    canMusicMode: isControllable(canControl, musicModeEntry),
    canMusicEffect: isControllable(canControl, musicEffectEntry),
    brightness: brightnessSetting.value,
    brightnessMin: brightnessSetting.min,
    brightnessMax: brightnessSetting.max,
    brightnessUnit: brightnessSetting.unit,
    colorTemp: colorTempSetting.value,
    colorTempMin: colorTempSetting.min,
    colorTempMax: colorTempSetting.max,
    colorTempStep: colorTempSetting.step,
    colorTempUnit: colorTempSetting.unit,
    transition: transitionSetting.value,
    transitionMin: transitionSetting.min,
    transitionMax: transitionSetting.max,
    transitionStep: transitionSetting.step,
    transitionUnit: transitionSetting.unit,
    effectSpeed: effectSpeedSetting.value,
    effectSpeedMin: effectSpeedSetting.min,
    effectSpeedMax: effectSpeedSetting.max,
    effectSpeedStep: effectSpeedSetting.step,
    effectSpeedUnit: effectSpeedSetting.unit,
    colorMode,
    effect: textValue(effectEntry),
    availableEffects,
    musicMode: toggleValue(musicModeEntry) ?? false,
    musicEffect: textValue(musicEffectEntry),
    musicEffects,
    canonicalColorState,
    colorHex: canonicalColorState ? rgbToHex(canonicalColorState) : '#ffffff',
    isWhiteMode,
    colorSectionInactive: colorMode !== null && isWhiteMode,
    colorTempSectionInactive: colorMode !== null && !isWhiteMode,
    settingsCount:
      (showHueSaturation ? 2 : 0) +
      (showEffectSelect ? 1 : 0) +
      (showEffectSpeed ? 1 : 0) +
      (musicModeEntry !== undefined ? 1 : 0) +
      (showMusicEffect ? 1 : 0) +
      (showTransition ? 1 : 0),
  }
}

type LightView = ReturnType<typeof deriveLightView>

function reportedHsOf(color: LightView['canonicalColorState']) {
  if (color?.hue != null && color?.saturation != null) {
    return { hue: color.hue, saturation: color.saturation }
  }
  return color ? rgbToHs(color) : { hue: 0, saturation: 100 }
}

interface LightControlState {
  device: TypedLightDevice
  deviceId: string
  inDrawer: boolean
  colorInputId: string
  effectSpeedLabelId: string
  isCommandPending: boolean
  brightnessPercent: number
  hueValue: number
  saturationValue: number
  brightnessValue: number
  colorTempValue: number
  transitionValue: number
  effectSpeedValue: number
  colorInputValue: string
  setHueValue: (value: number) => void
  setSaturationValue: (value: number) => void
  setBrightnessValue: (value: number) => void
  setColorTempValue: (value: number) => void
  setTransitionValue: (value: number) => void
  setEffectSpeedValue: (value: number) => void
}

interface LightHandlers {
  handleToggle: () => void
  handleBrightnessCommit: SliderCommit
  handleColorTempCommit: SliderCommit
  handleColorChange: (hex: string) => void
  handleHueSaturationCommit: (hue: number, saturation: number) => void
  handleEffectChange: (value: string) => void
  handleTransitionCommit: SliderCommit
  handleEffectSpeedCommit: SliderCommit
  handleMusicModeToggle: () => void
  handleMusicEffectChange: (value: string) => void
}

type LightRenderContext = LightView & LightControlState & Omit<LightHandlers, 'handleColorChange'>

function commitHexColor(mutation: CommandMutation, hex: string) {
  const rgb = hexToRgb(hex)
  if (rgb === null) return
  mutation.mutate([canonicalColor(LightCapabilityKeys.color, rgb)])
}

function createLightHandlers(
  view: LightView,
  mutation: CommandMutation,
): Omit<LightHandlers, 'handleColorChange'> {
  const { canToggle, canBrightness, canColorTemp, canColor, canTransition, canEffectSpeed, canEffect } = view
  const { canMusicMode, canMusicEffect, isOn, musicMode } = view

  return {
    handleToggle() {
      if (!canToggle) return
      mutation.mutate([canonicalToggle(LightCapabilityKeys.isOn, !isOn)])
    },
    handleBrightnessCommit(_, value) {
      if (!canBrightness) return
      mutation.mutate([canonicalNumber(LightCapabilityKeys.brightness, value as number)])
    },
    handleColorTempCommit(_, value) {
      if (!canColorTemp) return
      mutation.mutate([canonicalNumber(LightCapabilityKeys.colorTemperature, value as number)])
    },
    handleHueSaturationCommit(hue, saturation) {
      if (!canColor) return
      const space: CanonicalColorSpace = { model: CanonicalColorModel.HueSaturation, hue, saturation }
      mutation.mutate([canonicalColor(LightCapabilityKeys.color, hsToRgb(hue, saturation), space)])
    },
    handleEffectChange(value) {
      if (!canEffect) return
      mutation.mutate([canonicalOpenEnum(LightCapabilityKeys.effect, value)])
    },
    handleTransitionCommit(_, value) {
      if (!canTransition) return
      mutation.mutate([canonicalNumber(LightCapabilityKeys.transition, value as number)])
    },
    handleEffectSpeedCommit(_, value) {
      if (!canEffectSpeed) return
      mutation.mutate([canonicalNumber(LightCapabilityKeys.effectSpeed, value as number)])
    },
    handleMusicModeToggle() {
      if (!canMusicMode) return
      mutation.mutate([canonicalToggle(LightCapabilityKeys.musicMode, !musicMode)])
    },
    handleMusicEffectChange(value) {
      if (!canMusicEffect) return
      mutation.mutate([canonicalOpenEnum(LightCapabilityKeys.musicEffect, value)])
    },
  }
}

function renderCompact(c: LightRenderContext) {
  const { isOn, canToggle, showBrightness, brightness, brightnessUnit, brightnessPercent, handleToggle } = c
  return (
      <Box
        sx={{ display: 'flex', alignItems: 'center', gap: 1 }}
        data-testid="light-control-compact"
        data-state-on={String(isOn)}
      >
        <Box
          sx={{
            width: 32,
            height: 32,
            borderRadius: '50%',
            bgcolor: isOn ? lampDiscFill(brightness) : 'divider',
            border: '2px solid',
            borderColor: isOn ? 'warning.main' : 'grey.400',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            cursor: canToggle ? 'pointer' : 'default',
            transition: 'all 0.2s',
          }}
          onClick={handleToggle}
        >
          {getCategoryIcon('Light', { sx: bulbGlyphSx(isOn, '1rem') })}
        </Box>
        {!isOn ? (
          <Typography variant="caption" color="textSecondary">{OFF_LABEL}</Typography>
        ) : showBrightness && brightness !== null && (
          <Typography variant="caption" color="textSecondary">{formatNumber(brightnessPercent, brightnessUnit)}</Typography>
        )}
      </Box>
  )
}

function renderPowerCard(c: LightRenderContext) {
  const { device, inDrawer, isOn, isCommandPending, canToggle, showBrightness, brightness, brightnessUnit, brightnessPercent, handleToggle } = c
  return (
    <Box
      sx={{
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'space-between',
        p: 2,
        borderRadius: 2,
        bgcolor: isOn ? 'rgba(255, 200, 50, 0.12)' : 'surface.inset',
        border: '1px solid',
        borderColor: isOn ? 'rgba(255, 180, 30, 0.4)' : 'divider',
        transition: 'all 0.2s',
      }}
    >
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 2 }}>
        <Box
          sx={{
            width: 52,
            height: 52,
            borderRadius: '50%',
          bgcolor: isOn ? lampDiscFill(brightness) : 'divider',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            boxShadow: isOn ? '0 0 16px rgba(255, 200, 50, 0.5)' : 'none',
            transition: 'all 0.3s',
          }}
        >
          {getCategoryIcon('Light', { sx: bulbGlyphSx(isOn, '1.6rem') })}
        </Box>
        <Box>
          {inDrawer ? (
            <Typography variant="h5" sx={{ fontWeight: 700 }} data-testid="device-state-text">
              {isOn ? ON_LABEL : OFF_LABEL}
            </Typography>
          ) : (
            <>
              <Typography variant="body1" sx={{ fontWeight: 700 }}>
                {device.friendlyName}
              </Typography>
              <Typography variant="caption" color={isOn ? 'warningText' : 'textSecondary'} data-testid="device-state-text">
                {isOn ? `${ON_LABEL}${showBrightness && brightness !== null ? ' · ' + formatNumber(brightnessPercent, brightnessUnit) : ''}` : OFF_LABEL}
              </Typography>
            </>
          )}
        </Box>
      </Box>
      <Switch
        checked={isOn}
        onChange={handleToggle}
        disabled={!canToggle}
        color="warning"
        data-testid="device-toggle-switch"
        slotProps={{
          input: {
            'aria-label': `Toggle ${device.friendlyName ?? 'light'}`,
            'data-testid': 'device-toggle-input',
            'data-can-control': String(canToggle),
            'data-is-pending': String(isCommandPending)
          } as React.ComponentPropsWithRef<'input'>
        }}
      />
    </Box>
  )
}

function renderBrightness(c: LightRenderContext) {
  const { isOn, canBrightness, showBrightness, brightness, brightnessMin, brightnessMax, brightnessUnit, brightnessPercent, brightnessEntry, brightnessValue, setBrightnessValue, handleBrightnessCommit } = c
  if (!showBrightness) return null
  return (
    <Box sx={{ px: 1 }}>
      <Box sx={{ display: 'flex', justifyContent: 'space-between', mb: 0.5 }}>
        <Typography variant="caption" sx={{ fontWeight: 600 }}>{brightnessEntry?.label ?? 'Brightness'}</Typography>
        <Typography variant="caption" color="textSecondary" data-testid="brightness-value">{brightness === null ? '—' : formatNumber(brightnessPercent, brightnessUnit)}</Typography>
      </Box>
      <Slider
        value={brightnessValue}
        onChange={(_, v) => setBrightnessValue(v as number)}
        onChangeCommitted={handleBrightnessCommit}
        disabled={!canBrightness || !isOn}
        data-testid="brightness-slider"
        data-can-control={String(canBrightness)}
        min={brightnessMin}
        max={brightnessMax}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => `${formatNumber(v, brightnessUnit)}`}
        sx={{ color: isOn ? 'warning.main' : 'action.disabled' }}
      />
    </Box>
  )
}

function renderColorTemp(c: LightRenderContext) {
  const { isOn, canColorTemp, showColorTemp, colorTemp, colorTempMin, colorTempMax, colorTempStep, colorTempUnit, colorTempSectionInactive, colorTempEntry, colorTempValue, setColorTempValue, handleColorTempCommit } = c
  if (!showColorTemp) return null
  return (
    <Box
      sx={{ px: 1, opacity: colorTempSectionInactive ? 0.5 : 1 }}
      data-testid="color-temp-section"
      data-inactive={String(colorTempSectionInactive)}
    >
      <Box sx={{ display: 'flex', justifyContent: 'space-between', mb: 0.5 }}>
        <Typography variant="caption" sx={{ fontWeight: 600 }}>{colorTempEntry?.label ?? 'Color temperature'}</Typography>
        <Typography variant="caption" color="textSecondary" data-testid="color-temp-value">{colorTemp === null ? '—' : formatNumber(colorTempValue, colorTempUnit)}</Typography>
      </Box>
      <Slider
        value={colorTempValue}
        onChange={(_, v) => setColorTempValue(v as number)}
        onChangeCommitted={handleColorTempCommit}
        disabled={!canColorTemp || !isOn}
        data-testid="color-temp-slider"
        data-can-control={String(canColorTemp)}
        min={colorTempMin}
        max={colorTempMax}
        step={colorTempStep}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => `${formatNumber(v, colorTempUnit)}`}
        sx={{
          opacity: isOn ? 1 : 0.5,
          background: 'linear-gradient(to right, #ffd700, #ffffff, #6060ff)',
          '& .MuiSlider-thumb': { bgcolor: 'white', border: '2px solid grey' },
          '& .MuiSlider-track': { background: 'transparent', border: 'none' },
        }}
      />
    </Box>
  )
}

function LightColorPicker({ c, handleColorChange }: { c: LightRenderContext; handleColorChange: (hex: string) => void }) {
  const { colorInputId, canColor, showColor, colorSectionInactive, colorEntry, colorInputValue } = c
  if (!(showColor && canColor)) return null
  return (
    <Box
      sx={{ px: 1, display: 'flex', alignItems: 'center', gap: 1, opacity: colorSectionInactive ? 0.5 : 1 }}
      data-testid="color-picker"
      data-inactive={String(colorSectionInactive)}
    >
      <Typography
        component="label"
        htmlFor={colorInputId}
        variant="caption"
        sx={{ fontWeight: 600 }}
      >
        {colorEntry?.label ?? 'Color'}
      </Typography>
      <TextField
        type="color"
        size="small"
        value={colorInputValue}
        onChange={(e) => handleColorChange(e.target.value)}
        slotProps={{
          inputLabel: { shrink: true },
          htmlInput: {
            id: colorInputId,
            'aria-label': colorEntry?.label ?? 'Color',
            'data-testid': 'color-picker-input',
            'data-can-control': String(canColor),
          },
        }}
        sx={{ width: 56, '& input': { p: 0.5, height: 32, cursor: 'pointer' } }}
      />
    </Box>
  )
}

function renderColorSwatch(c: LightRenderContext) {
  const { canColor, showColor, canonicalColorState, colorEntry } = c
  if (!(showColor && !canColor && canonicalColorState)) return null
  return (
    <Box sx={{ px: 1, display: 'flex', alignItems: 'center', gap: 1 }} data-testid="color-swatch">
      <Typography variant="caption" sx={{ fontWeight: 600 }}>{colorEntry?.label ?? 'Color'}</Typography>
      <Box
        sx={{
          width: 24,
          height: 24,
          borderRadius: '50%',
          border: '1px solid',
          borderColor: 'grey.400',
          bgcolor: `rgb(${canonicalColorState.red}, ${canonicalColorState.green}, ${canonicalColorState.blue})`,
        }}
      />
    </Box>
  )
}

function renderHueSaturation(c: LightRenderContext) {
  const { showHueSaturation, colorSectionInactive, hueValue, saturationValue, setHueValue, setSaturationValue, handleHueSaturationCommit } = c
  if (!showHueSaturation) return null
  return (
    <Box
      sx={{ px: 1, opacity: colorSectionInactive ? 0.5 : 1 }}
      data-testid="color-hue-saturation"
      data-inactive={String(colorSectionInactive)}
    >
      <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
        <Typography variant="caption" color="textSecondary">Hue</Typography>
        <Typography variant="caption" color="textSecondary" data-testid="color-hue-value">{formatNumber(hueValue, 'degree')}</Typography>
      </Box>
      <Slider
        value={hueValue}
        onChange={(_, v) => setHueValue(v as number)}
        onChangeCommitted={(_, v) => handleHueSaturationCommit(v as number, saturationValue)}
        min={0}
        max={360}
        step={1}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => formatNumber(v, 'degree')}
        data-testid="color-hue-slider"
        sx={{
          '& .MuiSlider-rail, & .MuiSlider-track': {
            opacity: 1,
            border: 'none',
            background: 'linear-gradient(to right, #f00, #ff0, #0f0, #0ff, #00f, #f0f, #f00)',
          },
          '& .MuiSlider-thumb': { bgcolor: 'white', border: '2px solid grey' },
        }}
      />
      <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
        <Typography variant="caption" color="textSecondary">Saturation</Typography>
        <Typography variant="caption" color="textSecondary" data-testid="color-saturation-value">{formatNumber(saturationValue, 'percent')}</Typography>
      </Box>
      <Slider
        value={saturationValue}
        onChange={(_, v) => setSaturationValue(v as number)}
        onChangeCommitted={(_, v) => handleHueSaturationCommit(hueValue, v as number)}
        min={0}
        max={100}
        step={1}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => formatNumber(v, 'percent')}
        data-testid="color-saturation-slider"
      />
    </Box>
  )
}

function renderEffectSelect(c: LightRenderContext) {
  const { canEffect, showEffectSelect, effect, availableEffects, effectEntry, handleEffectChange } = c
  if (!(showEffectSelect && availableEffects)) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>{effectEntry?.label ?? 'Effect'}</Typography>
      <NotSetSelect
        fullWidth
        size="small"
        value={effect ?? ''}
        options={availableEffects.map((eff) => ({ value: eff, label: formatOpenEnumLabel(eff) }))}
        onChange={(e) => handleEffectChange(e.target.value)}
        disabled={!canEffect}
      />
    </Box>
  )
}

function renderEffectSpeed(c: LightRenderContext) {
  const { effectSpeedLabelId, isOn, canEffectSpeed, showEffectSpeed, effectSpeed, effectSpeedMin, effectSpeedMax, effectSpeedStep, effectSpeedUnit, effectSpeedEntry, effectSpeedValue, setEffectSpeedValue, handleEffectSpeedCommit } = c
  if (!showEffectSpeed) return null
  return (
    <Box sx={{ px: 1 }}>
      <Box sx={{ display: 'flex', justifyContent: 'space-between', mb: 0.5 }}>
        <Typography variant="caption" sx={{ fontWeight: 600 }} id={effectSpeedLabelId}>{effectSpeedEntry?.label ?? 'Effect speed'}</Typography>
        <Typography variant="caption" color="textSecondary">{effectSpeed === null ? '—' : `${formatNumber(effectSpeedValue, effectSpeedUnit)}`}</Typography>
      </Box>
      <Slider
        value={effectSpeedValue}
        onChange={(_, v) => setEffectSpeedValue(v as number)}
        onChangeCommitted={handleEffectSpeedCommit}
        disabled={!canEffectSpeed || !isOn}
        data-testid="effect-speed-slider"
        data-can-control={String(canEffectSpeed)}
        min={effectSpeedMin}
        max={effectSpeedMax}
        step={effectSpeedStep}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => `${formatNumber(v, effectSpeedUnit)}`}
        slotProps={{ input: { 'aria-labelledby': effectSpeedLabelId } }}
      />
    </Box>
  )
}

function renderMusicMode(c: LightRenderContext) {
  const { canMusicMode, musicMode, musicModeEntry, handleMusicModeToggle } = c
  if (!(musicModeEntry !== undefined)) return null
  return (
    <Box sx={{ px: 1, display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
      <Typography variant="caption" sx={{ fontWeight: 600 }}>{musicModeEntry.label ?? 'Music mode'}</Typography>
      <Switch
        checked={musicMode}
        onChange={handleMusicModeToggle}
        disabled={!canMusicMode}
        size="small"
        data-testid="music-mode-switch"
        slotProps={{
          input: {
            'aria-label': musicModeEntry.label ?? 'Music mode',
            'data-can-control': String(canMusicMode),
          } as React.ComponentPropsWithRef<'input'>,
        }}
      />
    </Box>
  )
}

function renderMusicEffect(c: LightRenderContext) {
  const { canMusicEffect, showMusicEffect, musicEffect, musicEffects, musicEffectEntry, handleMusicEffectChange } = c
  if (!(showMusicEffect && musicEffects)) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>{musicEffectEntry?.label ?? 'Music effect'}</Typography>
      <NotSetSelect
        fullWidth
        size="small"
        value={musicEffect ?? ''}
        options={musicEffects.map((eff) => ({ value: eff, label: formatOpenEnumLabel(eff) }))}
        onChange={(e) => handleMusicEffectChange(e.target.value)}
        disabled={!canMusicEffect}
        data-testid="music-effect-select"
      />
    </Box>
  )
}

function renderTransition(c: LightRenderContext) {
  const { canTransition, showTransition, transition, transitionMin, transitionMax, transitionStep, transitionUnit, transitionEntry, transitionValue, setTransitionValue, handleTransitionCommit } = c
  if (!showTransition) return null
  return (
    <Box sx={{ px: 1 }}>
      <Box sx={{ display: 'flex', justifyContent: 'space-between', mb: 0.5 }}>
        <Typography variant="caption" sx={{ fontWeight: 600 }}>{transitionEntry?.label ?? 'Transition'}</Typography>
        <Typography variant="caption" color="textSecondary" data-testid="transition-value">{transition === null ? '—' : formatNumber(transitionValue, transitionUnit)}</Typography>
      </Box>
      <Slider
        value={transitionValue}
        onChange={(_, v) => setTransitionValue(v as number)}
        onChangeCommitted={handleTransitionCommit}
        disabled={!canTransition}
        data-testid="transition-slider"
        data-can-control={String(canTransition)}
        min={transitionMin}
        max={transitionMax}
        step={transitionStep}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => `${formatNumber(v, transitionUnit)}`}
      />
    </Box>
  )
}

function renderColorModeBadge(c: LightRenderContext) {
  const { inDrawer, showColorMode, colorMode, isWhiteMode } = c
  if (!(!inDrawer && showColorMode && colorMode != null)) return null
  return (
    <Box sx={{ px: 1, display: 'flex', alignItems: 'center', gap: 1 }} data-testid="color-mode-badge">
      <Typography variant="caption" sx={{ fontWeight: 600 }}>Showing</Typography>
      <Chip
        label={isWhiteMode ? 'White' : 'Colour'}
        size="small"
        variant="outlined"
        data-testid="color-mode-chip"
      />
    </Box>
  )
}

export function LightDeviceControl({
  device,
  canControl,
  compact = false,
}: LightDeviceControlProps) {
  const { id: deviceId } = device
  const inDrawer = useDrawerPresentation() !== null

  const colorInputId = `light-color-input-${React.useId()}`
  const effectSpeedLabelId = `light-effect-speed-label-${React.useId()}`

  const view = deriveLightView(device, canControl)

  const reportedHs = reportedHsOf(view.canonicalColorState)
  const [hueValue, setHueValue] = useServerSyncedState(reportedHs.hue, 0)
  const [saturationValue, setSaturationValue] = useServerSyncedState(reportedHs.saturation, 100)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Light, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const [brightnessValue, setBrightnessValue] = useServerSyncedState(view.brightness, view.brightnessMin)
  const [colorTempValue, setColorTempValue] = useServerSyncedState(view.colorTemp, view.colorTempMin)
  const [transitionValue, setTransitionValue] = useServerSyncedState(view.transition, view.transitionMin)
  const [effectSpeedValue, setEffectSpeedValue] = useServerSyncedState(view.effectSpeed, view.effectSpeedMin)

  const [colorInputValue, setColorInputValue] = useServerSyncedState(view.colorHex, '#ffffff')
  const colorCommitTimerRef = React.useRef<ReturnType<typeof setTimeout> | null>(null)
  React.useEffect(
    () => () => {
      if (colorCommitTimerRef.current !== null) clearTimeout(colorCommitTimerRef.current)
    },
    [],
  )

  const handleColorChange = (hex: string) => {
    if (!view.canColor) return
    setColorInputValue(hex)
    if (colorCommitTimerRef.current !== null) clearTimeout(colorCommitTimerRef.current)
    colorCommitTimerRef.current = setTimeout(() => {
      colorCommitTimerRef.current = null
      commitHexColor(canonicalCommandMutation, hex)
    }, COLOR_COMMIT_DEBOUNCE_MS)
  }

  const handlers = createLightHandlers(view, canonicalCommandMutation)

  const context: LightRenderContext = {
    ...view,
    ...handlers,
    device,
    deviceId,
    inDrawer,
    colorInputId,
    effectSpeedLabelId,
    isCommandPending: canonicalCommandMutation.isPending,
    brightnessPercent: brightnessValue,
    hueValue,
    saturationValue,
    brightnessValue,
    colorTempValue,
    transitionValue,
    effectSpeedValue,
    colorInputValue,
    setHueValue,
    setSaturationValue,
    setBrightnessValue,
    setColorTempValue,
    setTransitionValue,
    setEffectSpeedValue,
  }

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={2} data-testid={`device-control-${deviceId}`}>
      {renderPowerCard(context)}
      {renderBrightness(context)}
      {renderColorTemp(context)}
      <LightColorPicker c={context} handleColorChange={handleColorChange} />
      {renderColorSwatch(context)}
      <DrawerSettings count={view.settingsCount}>
        {renderHueSaturation(context)}
        {renderEffectSelect(context)}
        {renderEffectSpeed(context)}
        {renderMusicMode(context)}
        {renderMusicEffect(context)}
        {renderTransition(context)}
      </DrawerSettings>
      {renderColorModeBadge(context)}
    </Stack>
  )
}
