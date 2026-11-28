import { describe, it, expect, beforeAll, afterAll, beforeEach } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { apiClient } from './api'
import {
  CanonicalDeviceType,
  CapabilityKind,
  canonicalToggle,
  canonicalNumber,
  canonicalEnum,
} from '../contracts/capabilityAvailability'

let capturedUrl: string | null = null
let capturedBody: unknown = null

const okResponse = {
  commandLogId: '00000000-0000-4000-8000-0000000000aa',
  deviceId: '00000000-0000-4000-8000-0000000000bb',
  commandName: 'light.brightness',
  status: 'Accepted',
  failureReason: null,
  createdAtUtc: '2026-06-04T12:00:00Z',
  completedAtUtc: null,
}

const server = setupServer(
  http.post('/api/devices/:id/canonical-commands', async ({ request }) => {
    capturedUrl = request.url
    capturedBody = await request.json()
    return HttpResponse.json(okResponse)
  }),
)

beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))
afterAll(() => server.close())
beforeEach(() => {
  capturedUrl = null
  capturedBody = null
})

describe('apiClient.devices.sendCanonicalCommand (canonical command wire contract)', () => {
  it('POSTs to the canonical-commands endpoint with the string-named canonical body and parses the response', async () => {
    const response = await apiClient.devices.sendCanonicalCommand('dev-1', {
      deviceType: CanonicalDeviceType.Light,
      values: [canonicalNumber('light.brightness', 42)],
    })

    expect(capturedUrl).toContain('/api/devices/dev-1/canonical-commands')
    expect(capturedBody).toEqual({
      deviceType: 'Light',
      values: [{ key: 'light.brightness', kind: 'Number', numberValue: 42 }],
    })
    expect(response.status).toBe('Accepted')
    expect(response.commandLogId).toBe(okResponse.commandLogId)
  })

  it('serialises a multi-value composite command (toggle + number) in order', async () => {
    await apiClient.devices.sendCanonicalCommand('dev-2', {
      deviceType: CanonicalDeviceType.Light,
      values: [canonicalToggle('light.isOn', true), canonicalNumber('light.brightness', 80)],
    })

    expect(capturedBody).toEqual({
      deviceType: 'Light',
      values: [
        { key: 'light.isOn', kind: 'Toggle', boolValue: true },
        { key: 'light.brightness', kind: 'Number', numberValue: 80 },
      ],
    })
  })

  it('serialises a canonical enum token (e.g. climate.mode = system_off)', async () => {
    await apiClient.devices.sendCanonicalCommand('dev-3', {
      deviceType: CanonicalDeviceType.Climate,
      values: [canonicalEnum('climate.mode', 'system_off')],
    })

    expect(capturedBody).toEqual({
      deviceType: 'Climate',
      values: [{ key: 'climate.mode', kind: CapabilityKind.Enum, tokenValue: 'system_off' }],
    })
  })

  it('rejects an empty values list before hitting the network (schema guard)', () => {
    expect(() =>
      apiClient.devices.sendCanonicalCommand('dev-4', { deviceType: CanonicalDeviceType.Light, values: [] }),
    ).toThrow()
    expect(capturedUrl).toBeNull()
  })
})

describe('a command the plugin did not deliver (502)', () => {
  const reason = "VirtualDevices 'set' command was not delivered to the simulator (outcome=NoSession)"
  const notDelivered = () =>
    HttpResponse.json(
      { status: 502, detail: reason, errorCode: 'device.command.failed', commandLogId: okResponse.commandLogId },
      { status: 502, headers: { 'content-type': 'application/problem+json' } },
    )

  it.each([
    ['logical canonical', '/api/devices/:id/canonical-commands', () =>
      apiClient.devices.sendCanonicalCommand('dev-1', { deviceType: CanonicalDeviceType.Light, values: [canonicalToggle('light.isOn', true)] })],
    ['logical by-value', '/api/devices/:id/canonical-commands/by-value', () =>
      apiClient.devices.sendCanonicalCommandByValue('dev-1', { values: { 'light.isOn': true } })],
    ['physical canonical', '/api/devices/sources/:id/canonical-commands', () =>
      apiClient.physicalDevices.sendCanonicalCommand('src-1', { deviceType: CanonicalDeviceType.Light, values: [canonicalToggle('light.isOn', true)] })],
  ])('rejects the %s call with the status and the reason', async (_name, path, send) => {
    server.use(http.post(path, notDelivered))

    await expect(send()).rejects.toMatchObject({ status: 502, message: reason, errorCode: 'device.command.failed' })
  })
})
