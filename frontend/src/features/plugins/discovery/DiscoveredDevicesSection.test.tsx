import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { DiscoveredDevicesSection } from './DiscoveredDevicesSection'
import { changesFrom } from '../../../test/changes'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

function candidate(id: string, suggested: string | null) {
  return {
    id,
    type: 'unifi',
    identifier: id,
    suggestedPluginTypeId: suggested,
    metadataJson: '{"hostname":"' + id + '"}',
    firstSeenUtc: '2026-06-26T00:00:00Z',
    lastSeenUtc: '2026-06-26T00:00:00Z',
    expiresAtUtc: '2030-01-01T00:00:00Z',
    dismissedAtUtc: null,
    prefillConfig: null,
  }
}

describe('DiscoveredDevicesSection Matched/All filter', () => {
  it('defaults to Matched (hides candidates without a suggested plugin), and All reveals them', async () => {
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([
      candidate('matched-1', 'esphome'),
      candidate('unmatched-1', null),
    ] as never)

    render(<DiscoveredDevicesSection />)

    expect(await screen.findAllByText('matched-1')).not.toHaveLength(0)
    expect(screen.queryAllByText('unmatched-1')).toHaveLength(0)

    await userEvent.click(screen.getByRole('button', { name: /all/i }))
    expect(await screen.findAllByText('unmatched-1')).not.toHaveLength(0)
    expect(screen.getAllByText('matched-1')).not.toHaveLength(0)
  })

  it('shows a hint to switch to All when devices exist but none are matched', async () => {
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([
      candidate('unmatched-1', null),
      candidate('unmatched-2', null),
    ] as never)

    render(<DiscoveredDevicesSection />)

    expect(await screen.findAllByText(/none are claimed|switch to all|match a known plugin/i)).not.toHaveLength(0)
    expect(screen.queryByText('No discovered devices')).not.toBeInTheDocument()
    expect(screen.queryByText(/Trigger a scan to search for devices/i)).not.toBeInTheDocument()

    expect(screen.queryAllByText('unmatched-1')).toHaveLength(0)

    await userEvent.click(screen.getByRole('button', { name: /show all/i }))
    expect(await screen.findAllByText('unmatched-1')).not.toHaveLength(0)
    expect(screen.getAllByText('unmatched-2')).not.toHaveLength(0)
  })

  it('shows the truly-empty state when no devices are discovered at all', async () => {
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([] as never)

    render(<DiscoveredDevicesSection />)

    expect(await screen.findByText('No discovered devices')).toBeInTheDocument()
    expect(screen.getByText(/Trigger a scan to search for devices/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /show all/i })).not.toBeInTheDocument()
  })
})

describe('DiscoveredDevicesSection with the plugin-install switch', () => {
  const signIn = (pluginInstall: boolean) => useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall }),
  })

  it('disables Configure with the plugin, explaining why, while the switch is off', async () => {
    signIn(false)
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([candidate('matched-1', 'esphome')] as never)

    render(<DiscoveredDevicesSection onConfigureWithPlugin={vi.fn()} />)

    const button = (await screen.findAllByRole('button', { name: /configure with esphome/i }))[0]
    expect(button).toBeDisabled()
    expect(button).toHaveAttribute('title', CAPABILITY_SWITCHED_OFF_TITLE)
  })

  it('keeps Configure with the plugin enabled while the switch is on', async () => {
    signIn(true)
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([candidate('matched-1', 'esphome')] as never)

    render(<DiscoveredDevicesSection onConfigureWithPlugin={vi.fn()} />)

    expect((await screen.findAllByRole('button', { name: /configure with esphome/i }))[0]).toBeEnabled()
  })
})

describe('DiscoveredDevicesSection scan', () => {
  it('shows progress until the scan is over, then its result and the devices it found', async () => {
    let finishScan = () => {}
    const scanned = new Promise<void>((resolve) => { finishScan = resolve })
    let found: unknown[] = []
    server.use(
      http.get('/api/discovery/candidates', () => HttpResponse.json(found)),
      http.post('/api/discovery/scan', async () => {
        await scanned
        found = [{ ...candidate('matched-1', 'esphome'), id: '3f2b8c1e-5d47-4a9b-8e36-1c0f7d2a9b54' }]
        return HttpResponse.json({ completedAtUtc: '2026-06-26T00:00:00Z', candidatesSeen: 1 })
      }),
    )
    render(<DiscoveredDevicesSection />)
    expect(await screen.findByText('No discovered devices')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Scan now' }))

    expect(await screen.findByRole('button', { name: 'Scanning…' })).toBeDisabled()
    finishScan()

    expect(await screen.findByText('Scan finished: 1 device seen')).toBeInTheDocument()
    await changesFrom()('DiscoveredCandidate')
    expect(await screen.findAllByText('matched-1')).not.toHaveLength(0)
    expect(screen.getByRole('button', { name: 'Scan now' })).toBeEnabled()
  })

  it('shows why a scan failed', async () => {
    server.use(
      http.post('/api/discovery/scan', () =>
        HttpResponse.json({ status: 502, detail: 'No discovery provider answered.' }, { status: 502 })),
    )
    render(<DiscoveredDevicesSection />)

    await userEvent.click(await screen.findByRole('button', { name: 'Scan now' }))

    expect(await screen.findByText('Scan failed: No discovery provider answered.')).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveClass('MuiAlert-colorError')
  })
})
