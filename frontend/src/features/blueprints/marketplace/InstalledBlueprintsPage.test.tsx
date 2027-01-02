import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import {
  blueprintInstallationsFixture,
  buildUser,
  installedBlueprintsFixture,
} from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'
import type { InstalledBlueprint } from '../../../contracts/generated/blueprints'
import { changesFrom } from '../../../test/changes'

beforeAll(async () => {
  vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue(installedBlueprintsFixture)
  await warmUpRoute(
    { path: '/app/blueprints/installed', user: userWithBlueprintsPermission },
    (wait) => screen.findByText('Motion-triggered Lights', {}, wait),
  )
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const userWithBlueprintsPermission = buildUser(['blueprints.install'])

describe('InstalledBlueprintsPage', () => {
  it('renders installed blueprint rows', async () => {
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue(installedBlueprintsFixture)

    await renderApp({ path: '/app/blueprints/installed', user: userWithBlueprintsPermission })

    expect(await screen.findByText('Motion-triggered Lights')).toBeInTheDocument()
    expect(await screen.findByText('Temperature Alert')).toBeInTheDocument()
  })

  it('shows empty state when nothing installed', async () => {
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])

    await renderApp({ path: '/app/blueprints/installed', user: userWithBlueprintsPermission })

    expect(await screen.findByText(/no blueprints installed/i)).toBeInTheDocument()
  })

  it('shows rollback button only for entries with prior versions', async () => {
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue(installedBlueprintsFixture)

    await renderApp({ path: '/app/blueprints/installed', user: userWithBlueprintsPermission })

    await screen.findByText('Motion-triggered Lights')

    const rollbackButtons = screen.queryAllByRole('button', { name: /rollback/i })
    expect(rollbackButtons).toHaveLength(1)
  })

  it('opens rollback dialog when rollback button clicked', async () => {
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue(installedBlueprintsFixture)
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([])

    const user = setupUser()
    await renderApp({ path: '/app/blueprints/installed', user: userWithBlueprintsPermission })

    await screen.findByText('Temperature Alert')
    const rollbackBtn = screen.getByRole('button', { name: /rollback/i })
    await user.click(rollbackBtn)

    await waitFor(() => {
      expect(screen.getByRole('dialog')).toBeInTheDocument()
    })
  })

  it('lists an installation whose blueprint left the catalogue and uninstalls it', async () => {
    const orphan: InstalledBlueprint = {
      installId: null,
      repositoryId: 'b1000000-0000-4000-8000-000000000009',
      repositoryName: null,
      blueprintSlug: 'gone-bp',
      blueprintName: 'gone-bp',
      installedVersion: '3.0.0',
      installedAtUtc: '2026-05-12T09:00:00Z',
      installedByUserId: 'b3000000-0000-4000-8000-000000000001',
      priorVersionCount: 0,
      leftCatalogue: true,
      installedYankedVersions: [],
    }
    const getInstalled = vi
      .spyOn(apiClient.blueprints, 'getInstalledBlueprints')
      .mockResolvedValueOnce([orphan])
      .mockResolvedValue([])
    const uninstall = vi.spyOn(apiClient.blueprints, 'uninstallBlueprint').mockResolvedValue({
      blueprintSlug: 'gone-bp',
      installsRemoved: 0,
      deletedWorkflowIds: [],
      retainedWorkflowIds: [],
    })

    const user = setupUser()
    await renderApp({ path: '/app/blueprints/installed', user: userWithBlueprintsPermission })

    expect(await screen.findByText('Left the catalogue')).toBeInTheDocument()
    expect(screen.getByText('Repository removed')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'gone-bp' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /rollback/i })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /uninstall/i }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /uninstall/i }))

    await waitFor(() =>
      expect(uninstall).toHaveBeenCalledWith('b1000000-0000-4000-8000-000000000009', 'gone-bp', true),
    )
    await changesFrom()('Blueprint')
    await waitFor(() => expect(getInstalled).toHaveBeenCalledTimes(2))
    expect(await screen.findByText(/no blueprints installed/i)).toBeInTheDocument()
  })

  it('labels every installed version that is withdrawn, not only the newest one', async () => {
    const row: InstalledBlueprint = {
      ...installedBlueprintsFixture[0]!,
      installedVersion: '2.0.0',
      installedYankedVersions: ['1.0.0'],
    }
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([row])
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue(
      ['2.0.0', '1.0.0'].map((installedVersion) => ({
        ...blueprintInstallationsFixture[0]!,
        repositoryId: row.repositoryId,
        blueprintId: row.blueprintSlug,
        installedVersion,
      })),
    )

    await renderApp({ path: '/app/blueprints/installed', user: userWithBlueprintsPermission })

    expect((await screen.findByText('Yanked')).closest('.MuiChip-root')?.previousElementSibling).toHaveTextContent('1.0.0')
    expect(screen.getAllByText('Yanked')).toHaveLength(1)
  })

  it('navigates back to marketplace on Back button click', async () => {
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])

    const user = setupUser()
    const { router } = await renderApp({ path: '/app/blueprints/installed', user: userWithBlueprintsPermission })

    const backBtn = await screen.findByRole('button', { name: /marketplace/i })
    await user.click(backBtn)

    await waitFor(() => {
      expect(router.state.location.pathname).toBe('/app/blueprints/marketplace')
    })
  })
})
