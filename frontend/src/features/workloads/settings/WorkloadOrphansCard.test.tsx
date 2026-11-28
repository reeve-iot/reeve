import { describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'

import { render } from '../../../test/render'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { WorkloadOrphansCard } from './WorkloadOrphansCard'
import type { WorkloadOrphan } from '../../../contracts/workloadContracts'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'

const ownOrphan: WorkloadOrphan = {
  instanceId: '11111111-1111-1111-1111-111111111111',
  containerNames: ['reeve-wl-virtual-devices-simulator-aaaa'],
  containerIds: ['sha256:aaaa'],
  pluginTypeId: 'virtual-devices',
  workloadId: 'simulator',
  foreignInstallationId: null,
  isForeign: false,
}

const FOREIGN_INSTALLATION_ID = 'e6a0b6d5-84c6-422e-9d16-db8738a7c0eb'

const foreignOrphan: WorkloadOrphan = {
  ...ownOrphan,
  instanceId: '22222222-2222-2222-2222-222222222222',
  containerNames: ['reeve-wl-virtual-devices-simulator-bbbb'],
  foreignInstallationId: FOREIGN_INSTALLATION_ID,
  isForeign: true,
}

describe('WorkloadOrphansCard', () => {
  it('renders nothing when nothing is stranded', async () => {
    vi.spyOn(apiClient.workloads, 'orphans').mockResolvedValue([])

    render(<WorkloadOrphansCard />)

    await waitFor(() => expect(apiClient.workloads.orphans).toHaveBeenCalled())
    expect(screen.queryByTestId('workload-orphans-card')).not.toBeInTheDocument()
  })

  it('removes one of this installation own containers without a second prompt', async () => {
    vi.spyOn(apiClient.workloads, 'orphans').mockResolvedValue([ownOrphan])
    const purge = vi
      .spyOn(apiClient.workloads, 'purgeOrphan')
      .mockResolvedValue({ instanceId: ownOrphan.instanceId, removedContainers: 1 })

    render(<WorkloadOrphansCard />)

    await userEvent.click(await screen.findByTestId('workload-orphan-remove'))

    expect(purge).toHaveBeenCalledWith(ownOrphan.instanceId, false)
  })

  it('requires an acknowledgement, and shows the installation id, before removing a foreign group', async () => {
    vi.spyOn(apiClient.workloads, 'orphans').mockResolvedValue([foreignOrphan])
    const purge = vi
      .spyOn(apiClient.workloads, 'purgeOrphan')
      .mockResolvedValue({ instanceId: foreignOrphan.instanceId, removedContainers: 1 })

    render(<WorkloadOrphansCard />)

    await userEvent.click(await screen.findByTestId('workload-orphan-remove'))
    expect(purge).not.toHaveBeenCalled()

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent(FOREIGN_INSTALLATION_ID)

    await userEvent.click(screen.getByTestId('workload-orphan-confirm-foreign'))
    expect(purge).toHaveBeenCalledWith(foreignOrphan.instanceId, true)
  })

  it('says it could not look, rather than showing nothing, when the runtime is unreachable', async () => {
    vi.spyOn(apiClient.workloads, 'orphans').mockRejectedValue(new ApiError('Service Unavailable', 503))

    render(<WorkloadOrphansCard />)

    expect(await screen.findByTestId('workload-orphans-card')).toBeInTheDocument()
    expect(screen.getByText(/could not inspect the container runtime/i)).toBeInTheDocument()
  })

  it('shows a generic load error, not the runtime banner, for a failure that is not a 503', async () => {
    vi.spyOn(apiClient.workloads, 'orphans').mockRejectedValue(new ApiError('Internal Server Error', 500))

    render(<WorkloadOrphansCard />)

    expect(await screen.findByText(/could not load stranded workloads/i)).toBeInTheDocument()
    expect(screen.queryByText(/could not inspect the container runtime/i)).not.toBeInTheDocument()
  })
})

describe('WorkloadOrphansCard with workload operations switched off', () => {
  it('keeps the list and disables the removal with the notice', async () => {
    vi.spyOn(apiClient.workloads, 'orphans').mockResolvedValue([ownOrphan])
    const purge = vi.spyOn(apiClient.workloads, 'purgeOrphan')
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
    })

    try {
      render(<WorkloadOrphansCard />)

      expect(await screen.findByTestId('workload-orphan-remove')).toBeDisabled()
      expect(screen.getByText('virtual-devices · simulator')).toBeInTheDocument()
      expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
      expect(purge).not.toHaveBeenCalled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})
