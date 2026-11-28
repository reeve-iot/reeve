import { screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { DiscoveredDevicesPage } from './DiscoveredDevicesPage'

beforeEach(() => {
  useAuthStore.setState({ user: buildUser(['integrations.manage', 'devices.manage']), status: 'authenticated' })
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('DiscoveredDevicesPage', () => {
  it('renders the discovered-devices section inside the Devices tab group', async () => {
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([] as never)

    render(<DiscoveredDevicesPage />)

    expect(screen.getByRole('heading', { name: /discovered devices/i })).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Discovered' })).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Merge suggestions' })).toBeInTheDocument()
    expect(await screen.findByTestId('discovered-devices-section')).toBeInTheDocument()
  })

  it('hides the Discovered and Merge suggestions tabs from a user who may not manage integrations or devices', async () => {
    useAuthStore.setState({ user: buildUser(['devices.view', 'devices.control']), status: 'authenticated' })
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([] as never)

    render(<DiscoveredDevicesPage />)

    expect(await screen.findByRole('heading', { name: /discovered devices/i })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Discovered' })).not.toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Merge suggestions' })).not.toBeInTheDocument()
  })
})
