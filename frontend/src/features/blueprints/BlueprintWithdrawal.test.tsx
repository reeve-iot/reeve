import { screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import {
  blueprintInstallationsFixture,
  blueprintMarketplaceDetailFixture,
  blueprintsFixture,
  installedBlueprintsFixture,
} from '../../test/fixtures'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { BlueprintDetailDialog } from './BlueprintDetailDialog'
import { InstallBlueprintDialog } from './InstallBlueprintDialog'
import { RepairBlueprintDialog } from './RepairBlueprintDialog'
import { BlueprintInstallDialog } from './marketplace/BlueprintInstallDialog'
import { BlueprintRollbackDialog } from './marketplace/BlueprintRollbackDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('a yanked blueprint version', () => {
  it('is installed from the catalogue only after the user confirms', async () => {
    const install = vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockReturnValue(new Promise(() => {}))
    const user = setupUser()
    render(
      <InstallBlueprintDialog
        repoId="aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"
        blueprintId="motion-lights"
        blueprintName="Motion Lights"
        blueprintVersion="2.0.0"
        yanked
        hasCSharpScriptNodes={false}
        holdsCSharpScript={false}
        trustLevel="Verified"
        folders={[]}
        onClose={vi.fn()}
        onInstalled={vi.fn()}
      />,
    )

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    expect(await screen.findByText(/version \(2\.0\.0\) has been yanked/i)).toBeInTheDocument()
    expect(install).not.toHaveBeenCalled()

    await user.click(screen.getByRole('button', { name: /install anyway/i }))

    await waitFor(() => expect(install).toHaveBeenCalledOnce())
  })

  it('is installed from the marketplace only after the user confirms', async () => {
    const install = vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockReturnValue(new Promise(() => {}))
    const user = setupUser()
    render(
      <BlueprintInstallDialog
        open
        detail={{ ...blueprintMarketplaceDetailFixture, yanked: true }}
        onClose={vi.fn()}
        onInstalled={vi.fn()}
      />,
    )

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    expect(await screen.findByText(/has been yanked/i)).toBeInTheDocument()
    expect(install).not.toHaveBeenCalled()

    await user.click(screen.getByRole('button', { name: /install anyway/i }))

    await waitFor(() => expect(install).toHaveBeenCalledOnce())
  })

  it('is rolled back to only after the user confirms', async () => {
    const installed = installedBlueprintsFixture[1]!
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([{
      ...blueprintInstallationsFixture[0]!,
      repositoryId: installed.repositoryId,
      blueprintId: installed.blueprintSlug,
      installedVersion: installed.installedVersion,
    }])
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: true, installedAtUtc: '2026-04-01T00:00:00Z' },
    ])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockReturnValue(new Promise(() => {}))
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint').mockReturnValue(new Promise(() => {}))
    const user = setupUser()
    render(
      <BlueprintRollbackDialog open installed={installed} onClose={vi.fn()} onRolledBack={vi.fn()} />,
    )

    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    expect(await screen.findByText(/version \(2\.0\.0\) has been yanked/i)).toBeInTheDocument()
    expect(rollback).not.toHaveBeenCalled()

    await user.click(screen.getByRole('button', { name: /install anyway/i }))

    await waitFor(() => expect(rollback).toHaveBeenCalledOnce())
  })

  it('is updated to by hand only after the user confirms, and is not called an update', async () => {
    const installation = blueprintInstallationsFixture[1]!
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({
      ...blueprintsFixture[0]!,
      repositoryId: installation.repositoryId,
      blueprintId: installation.blueprintId,
      version: '9.0.0',
      installedVersion: installation.installedVersion,
      updateAvailable: false,
      yanked: true,
      minPlatformVersion: null,
      contentJson: null,
      hasCSharpScriptNodes: false,
      scriptNodeIds: [],
      inputsSchemaJson: null,
    })
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([installation])
    const update = vi.spyOn(apiClient.blueprints, 'updateInstallation').mockReturnValue(new Promise(() => {}))
    const user = setupUser()
    render(
      <BlueprintDetailDialog repoId={installation.repositoryId} blueprintId={installation.blueprintId} folders={[]} onClose={vi.fn()} />,
    )

    await user.click(await screen.findByRole('button', { name: /^update$/i }))

    expect(screen.queryByText(/an update is available/i)).not.toBeInTheDocument()
    expect(await screen.findByText(/version \(9\.0\.0\) has been yanked/i)).toBeInTheDocument()
    expect(update).not.toHaveBeenCalled()
  })

  it('is moved to by a repair only after the user confirms', async () => {
    const installation = blueprintInstallationsFixture[1]!
    vi.spyOn(apiClient.blueprints, 'getInstallation').mockResolvedValue(installation)
    vi.spyOn(apiClient.blueprints, 'getBindingErrors').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({
      ...blueprintsFixture[0]!,
      version: '9.0.0',
      yanked: true,
      minPlatformVersion: null,
      contentJson: null,
      hasCSharpScriptNodes: false,
      scriptNodeIds: [],
      inputsSchemaJson: null,
    })
    const repair = vi.spyOn(apiClient.blueprints, 'repairInstallation').mockReturnValue(new Promise(() => {}))
    const user = setupUser()
    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )

    await screen.findByText(/moves this installation/i)
    await user.click(screen.getByRole('button', { name: /^repair$/i }))

    expect(await screen.findByText(/version \(9\.0\.0\) has been yanked/i)).toBeInTheDocument()
    expect(repair).not.toHaveBeenCalled()
  })
})
