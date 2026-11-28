import { useState } from 'react'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { findEnabled, setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { networkAttachmentWire } from '../../../test/workloadWire'
import { NetworkAttachmentPicker } from './NetworkAttachmentPicker'
import type { WorkloadProviderName } from './wizardTypes'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const PARAM = 'network.attachments'

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function net(overrides: Record<string, unknown>): Record<string, unknown> {
  return { ...networkAttachmentWire(typeof overrides.name === 'string' ? overrides.name : 'iot-macvlan'), ...overrides }
}

function stubEnumeration(body: Record<string, unknown>): { calls: () => number } {
  let calls = 0
  server.use(
    http.get('/api/workloads/network-attachments', () => {
      calls += 1
      return HttpResponse.json({ unavailableReason: null, ...body })
    }),
  )
  return { calls: () => calls }
}

function Harness({
  provider,
  initialValue = '',
  onChangeSpy,
}: {
  provider: WorkloadProviderName | null
  initialValue?: string
  onChangeSpy?: (value: string) => void
}) {
  const [value, setValue] = useState(initialValue)
  return (
    <NetworkAttachmentPicker
      name={PARAM}
      label="Network attachments"
      helperText="Pick one or more networks. The order matters — the first is the one routing prefers."
      value={value}
      onChange={(next) => {
        onChangeSpy?.(next)
        setValue(next)
      }}
      provider={provider}
    />
  )
}

function renderPicker(args: {
  provider: WorkloadProviderName | null
  initialValue?: string
}): { onChange: ReturnType<typeof vi.fn> } {
  const onChange = vi.fn<(value: string) => void>()
  wrap(<Harness provider={args.provider} initialValue={args.initialValue} onChangeSpy={onChange} />)
  return { onChange }
}

describe('NetworkAttachmentPicker — ordered multi-select', () => {
  it('appends selections in the operator ORDER and never sorts them', async () => {
    stubEnumeration({
      provider: 'kubernetes',
      items: [net({ name: 'alpha-net' }), net({ name: 'zulu-net' })],
    })
    const user = setupUser()
    const { onChange } = renderPicker({ provider: 'kubernetes' })

    const combobox = await screen.findByRole('combobox')
    await user.click(await findEnabled(() => combobox))
    await user.click(await screen.findByRole('option', { name: /zulu-net/ }))
    await waitFor(() => expect(onChange).toHaveBeenLastCalledWith('zulu-net'))

    await user.click(await findEnabled(() => screen.getByRole('combobox')))
    await user.click(await screen.findByRole('option', { name: /alpha-net/ }))
    await waitFor(() => expect(onChange).toHaveBeenLastCalledWith('zulu-net,alpha-net'))

    const chips = screen.getByTestId(`network-attachment-chips-${PARAM}`)
    const order = Array.from(chips.querySelectorAll('[data-testid^="network-attachment-chip-"]')).map((el) =>
      el.getAttribute('data-testid'),
    )
    expect(order).toEqual(['network-attachment-chip-zulu-net', 'network-attachment-chip-alpha-net'])
    expect(screen.getByText('1. zulu-net')).toBeInTheDocument()
    expect(screen.getByText('2. alpha-net')).toBeInTheDocument()
  })

  it('reorders an existing selection and writes the new ORDER back', async () => {
    stubEnumeration({ provider: 'kubernetes', items: [net({ name: 'alpha-net' }), net({ name: 'zulu-net' })] })
    const user = setupUser()
    const { onChange } = renderPicker({ provider: 'kubernetes', initialValue: 'alpha-net,zulu-net' })

    await user.click(await screen.findByRole('button', { name: 'Move zulu-net earlier' }))
    await waitFor(() => expect(onChange).toHaveBeenLastCalledWith('zulu-net,alpha-net'))
    expect(screen.getByRole('button', { name: 'Move zulu-net earlier' })).toBeDisabled()
  })

  it('removes a chip and drops that name from the value', async () => {
    stubEnumeration({ provider: 'kubernetes', items: [net({ name: 'alpha-net' }), net({ name: 'zulu-net' })] })
    const user = setupUser()
    const { onChange } = renderPicker({ provider: 'kubernetes', initialValue: 'alpha-net,zulu-net' })

    const chip = await screen.findByTestId('network-attachment-chip-alpha-net')
    await user.click(chip.querySelector('svg')!)
    await waitFor(() => expect(onChange).toHaveBeenLastCalledWith('zulu-net'))
  })

  it('offers every listed network by name, including one the listing marked not selectable', async () => {
    stubEnumeration({
      provider: 'docker',
      items: [
        net({ name: 'reeve-workloads', driver: 'bridge', selectable: false, detail: 'x' }),
        net({ name: 'operator-macvlan' }),
      ],
    })
    const user = setupUser()
    renderPicker({ provider: 'docker', initialValue: 'operator-macvlan' })

    await user.click(await findEnabled(() => screen.getByRole('combobox')))
    const defaultOption = await screen.findByTestId('network-attachment-option-reeve-workloads')
    expect(defaultOption).not.toHaveAttribute('aria-disabled')
    expect(defaultOption).toHaveTextContent(/^reeve-workloads$/)
    const chosen = screen.getByTestId('network-attachment-option-operator-macvlan')
    expect(chosen).toHaveTextContent(/^operator-macvlan$/)
    expect(chosen).toHaveAttribute('aria-disabled', 'true')
  })
})

describe('NetworkAttachmentPicker — degraded enumeration is DISABLED, never free text', () => {
  const cases: { reason: string; copy: RegExp }[] = [
    { reason: 'multus-not-installed', copy: /Multus .* is not installed/i },
    { reason: 'forbidden', copy: /not allowed to read network attachment definitions/i },
    { reason: 'provider-unavailable', copy: /could not reach the provider/i },
    { reason: 'none-in-namespace', copy: /no network attachment definition exists/i },
  ]

  for (const { reason, copy } of cases) {
    it(`is DISABLED with the reason "${reason}" shown, and renders NO text input`, async () => {
      stubEnumeration({ provider: 'kubernetes', items: [], unavailableReason: reason })
      renderPicker({ provider: 'kubernetes' })

      const field = await screen.findByTestId(`param-field-${PARAM}`)
      expect(await screen.findByTestId(`network-attachment-unavailable-${PARAM}`)).toHaveTextContent(copy)
      expect(screen.getByTestId(`network-attachment-unavailable-reason-${PARAM}`)).toHaveTextContent(reason)
      expect(field.querySelector('input')).toBeDisabled()
      expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
      expect(screen.queryByTestId(`network-attachment-manual-note-${PARAM}`)).not.toBeInTheDocument()
    })
  }

  it('is DISABLED with a reason when the enumeration READ FAILS (fail-closed, not free text)', async () => {
    server.use(
      http.get('/api/workloads/network-attachments', () => new HttpResponse(null, { status: 500 })),
    )
    renderPicker({ provider: 'kubernetes' })

    expect(await screen.findByTestId(`network-attachment-unavailable-${PARAM}`)).toHaveTextContent(
      /could not read the networks available for attachment/i,
    )
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
  })

  it('is DISABLED when the enumeration lists no network at all', async () => {
    stubEnumeration({ provider: 'docker', items: [] })
    renderPicker({ provider: 'docker' })

    expect(await screen.findByTestId(`network-attachment-unavailable-${PARAM}`)).toHaveTextContent(
      /No network is available to attach/i,
    )
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
  })
})

describe('NetworkAttachmentPicker — the free-text fallback is scoped to MANUAL', () => {
  it('renders validated free text with the cannot-verify note, and never asks for an enumeration', async () => {
    const enumeration = stubEnumeration({ provider: 'manual', items: [], unavailableReason: 'not-supported' })
    const user = setupUser()
    const { onChange } = renderPicker({ provider: 'manual' })

    const field = await screen.findByTestId(`param-field-${PARAM}`)
    const input = field.querySelector('input')!
    expect(input).not.toBeDisabled()
    expect(screen.getByTestId(`network-attachment-manual-note-${PARAM}`)).toHaveTextContent(
      /Reeve cannot verify a network it did not create or enumerate/i,
    )
    expect(screen.getByTestId(`network-attachment-manual-note-${PARAM}`)).toHaveTextContent(
      /Kubernetes, Compose and Helm/i,
    )

    await user.type(input, 'macvlan-lan.x')
    await waitFor(() => expect(onChange).toHaveBeenLastCalledWith('macvlan-lan.x'))

    expect(enumeration.calls()).toBe(0)
  })

  it('refuses a value the backend refuses — an uppercase name, a duplicate, a blank entry and a ninth network', async () => {
    stubEnumeration({ provider: 'manual', items: [], unavailableReason: 'not-supported' })

    const { unmount } = wrap(<Harness provider="manual" initialValue="Macvlan_Lan-x" />)
    expect(await screen.findByText(/is not a usable network name here/i)).toBeInTheDocument()
    unmount()
    cleanup()

    wrap(<Harness provider="manual" initialValue="a-net,a-net" />)
    expect(await screen.findByText(/is listed twice/i)).toBeInTheDocument()
    cleanup()

    wrap(<Harness provider="manual" initialValue="a-net,,b-net" />)
    expect(await screen.findByText(/Remove the empty entry/i)).toBeInTheDocument()
    cleanup()

    wrap(<Harness provider="manual" initialValue="n1,n2,n3,n4,n5,n6,n7,n8,n9" />)
    expect(await screen.findByText(/At most 8 networks/i)).toBeInTheDocument()
    cleanup()

    for (const accepted of ['', 'macvlan-lan.x', 'n1,n2,n3,n4,n5,n6,n7,n8']) {
      wrap(<Harness provider="manual" initialValue={accepted} />)
      await screen.findByTestId(`param-field-${PARAM}`)
      expect(screen.queryByText(/is not a usable network name here/i)).not.toBeInTheDocument()
      expect(screen.queryByText(/At most 8 networks/i)).not.toBeInTheDocument()
      cleanup()
    }
  })
})
