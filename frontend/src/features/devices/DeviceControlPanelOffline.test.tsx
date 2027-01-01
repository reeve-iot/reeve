import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { AppThemeProvider } from '../../lib/theme-provider'
import { DeviceControlPanel } from './DeviceControlPanel'

afterEach(cleanup)

const toggle = (key: string) => ({ key, kind: 'Toggle', controllable: true, label: key })
const range = (key: string) => ({ key, kind: 'Number', controllable: true, label: key, min: 0, max: 100, step: 1 })
const choice = (key: string, allowedTokens: string[]) => ({ key, kind: 'Enum', controllable: true, label: key, allowedTokens })
const on = { kind: 'Toggle', toggle: true }
const half = { kind: 'Number', number: 50 }
const chosen = (text: string) => ({ kind: 'Enum', text })

const devices: [string, object[], Record<string, object>][] = [
  ['Light', [toggle('light.isOn'), range('light.brightness')], { 'light.isOn': on, 'light.brightness': half }],
  ['Climate', [range('climate.targetTemperature'), choice('climate.mode', ['heat', 'off'])], { 'climate.targetTemperature': half, 'climate.mode': chosen('heat') }],
  ['Cover', [choice('cover.state', ['open', 'close', 'stop']), range('cover.position')], { 'cover.position': half }],
  ['Lock', [choice('lock.state', ['lock', 'unlock'])], { 'lock.state': chosen('lock') }],
  ['Valve', [toggle('valve.isOpen'), range('valve.position')], { 'valve.isOpen': on, 'valve.position': half }],
  ['Fan', [toggle('fan.isOn'), range('fan.percent')], { 'fan.isOn': on, 'fan.percent': half }],
  ['Siren', [toggle('siren.isOn')], { 'siren.isOn': on }],
  ['Vacuum', [choice('vacuum.command', ['start', 'pause', 'returnToBase'])], { 'vacuum.activity': chosen('docked') }],
  ['Camera', [toggle('camera.recording'), toggle('camera.motionDetection')], { 'camera.recording': on, 'camera.motionDetection': on }],
]

const controlRoles = ['switch', 'slider', 'button', 'combobox', 'radio', 'checkbox', 'textbox', 'spinbutton'] as const

function enabledControls(availability: string, deviceType: string, capabilities: object[], canonicalState: object) {
  const device = {
    id: '11111111-2222-3333-4444-555555555555',
    deviceType,
    friendlyName: deviceType,
    availability,
    effectiveAccess: { canView: true, canControl: true },
    availabilityDescriptor: { deviceType, capabilities },
    canonicalState,
    unmappedProperties: [],
  } as unknown as TypedDeviceSummary
  render(
    <QueryClientProvider client={new QueryClient()}>
      <AppThemeProvider>
        <DeviceControlPanel device={device} />
      </AppThemeProvider>
    </QueryClientProvider>,
  )
  const enabled = controlRoles
    .flatMap((role) => screen.queryAllByRole(role))
    .filter((control) => !control.matches(':disabled') && control.getAttribute('aria-disabled') !== 'true' && !control.closest('.Mui-disabled'))
    .map((control) => control.getAttribute('aria-label') ?? control.textContent)
  cleanup()
  return enabled
}

describe('an offline device that still has its last values', () => {
  it.each(devices)('has no enabled control as a %s, and has them again once it is back', (deviceType, capabilities, state) => {
    expect(enabledControls('Offline', deviceType, capabilities, state)).toEqual([])
    expect(enabledControls('Online', deviceType, capabilities, state)).not.toEqual([])
  })
})
