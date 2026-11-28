import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { UnmappedPropertiesPanel } from './UnmappedPropertiesPanel'
import type { UnmappedPropertyResponse } from '../../../contracts/deviceContracts'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'

const acceptedResponse = {
  commandLogId: '00000000-0000-0000-0000-000000000001',
  deviceId: 'dev-1',
  commandName: 'raw',
  status: 'Accepted',
  failureReason: null,
  createdAtUtc: '2026-06-08T00:00:00Z',
  completedAtUtc: '2026-06-08T00:00:00Z',
}

function makeProperty(overrides: Partial<UnmappedPropertyResponse>): UnmappedPropertyResponse {
  return {
    key: 'vendor.raw_mode',
    displayName: 'Raw Mode',
    valueType: 'Enum',
    currentValue: 'auto',
    allowedValues: ['auto', 'manual'],
    minValue: null,
    maxValue: null,
    isReadOnly: false,
    unit: null,
    description: null,
    ...overrides,
  }
}

function createWrapper() {
  const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

async function expandPanel(user: ReturnType<typeof setupUser>) {
  await user.click(screen.getByRole('button', { name: /advanced \/ unmapped properties/i }))
}

beforeEach(() => {
  vi.restoreAllMocks()
})

describe('UnmappedPropertiesPanel (raw-property write)', () => {
  it('toggling a boolean property writes it through setRawProperties as an explicit { properties } map', async () => {
    const user = setupUser()
    const setRawProperties = vi
      .spyOn(apiClient.devices, 'setRawProperties')
      .mockResolvedValue(acceptedResponse)
    const property = makeProperty({
      key: 'vendor.night_mode',
      valueType: 'Boolean',
      currentValue: false,
      allowedValues: null,
    })

    render(
      <UnmappedPropertiesPanel deviceId="dev-1" properties={[property]} canControl />,
      { wrapper: createWrapper() },
    )
    await expandPanel(user)

    await user.click(screen.getByRole('switch'))

    await waitFor(() => {
      expect(setRawProperties).toHaveBeenCalledWith('dev-1', {
        properties: { 'vendor.night_mode': true },
      })
    })
  })

  it('the Update button on an enum property writes the chosen raw value verbatim (no coercion)', async () => {
    const user = setupUser()
    const setRawProperties = vi
      .spyOn(apiClient.devices, 'setRawProperties')
      .mockResolvedValue(acceptedResponse)
    const property = makeProperty({ key: 'vendor.raw_mode', currentValue: 'auto' })

    render(
      <UnmappedPropertiesPanel deviceId="dev-1" properties={[property]} canControl />,
      { wrapper: createWrapper() },
    )
    await expandPanel(user)

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'manual' }))
    await user.click(screen.getByRole('button', { name: /update/i }))

    await waitFor(() => {
      expect(setRawProperties).toHaveBeenCalledWith('dev-1', {
        properties: { 'vendor.raw_mode': 'manual' },
      })
    })
  })

  it('surfaces a raw-write failure (e.g. 400 Unsupported property) to the user instead of swallowing it', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.devices, 'setRawProperties').mockRejectedValue(
      new ApiError('Unsupported property', 400),
    )
    const property = makeProperty({
      key: 'vendor.night_mode',
      valueType: 'Boolean',
      currentValue: false,
      allowedValues: null,
    })

    render(
      <UnmappedPropertiesPanel deviceId="dev-1" properties={[property]} canControl />,
      { wrapper: createWrapper() },
    )
    await expandPanel(user)

    await user.click(screen.getByRole('switch'))

    const alert = await screen.findByTestId('raw-property-error-vendor.night_mode')
    expect(alert).toHaveTextContent('Unsupported property')
  })

  it('does not write when the user lacks control', async () => {
    const user = setupUser()
    const setRawProperties = vi
      .spyOn(apiClient.devices, 'setRawProperties')
      .mockResolvedValue(acceptedResponse)
    const property = makeProperty({
      key: 'vendor.night_mode',
      valueType: 'Boolean',
      currentValue: false,
      allowedValues: null,
    })

    render(
      <UnmappedPropertiesPanel deviceId="dev-1" properties={[property]} canControl={false} />,
      { wrapper: createWrapper() },
    )
    await expandPanel(user)

    expect(screen.getByRole('switch')).toBeDisabled()
    expect(setRawProperties).not.toHaveBeenCalled()
  })
})
