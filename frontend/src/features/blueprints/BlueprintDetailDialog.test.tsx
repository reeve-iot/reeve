import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { ApiError } from '../../lib/apiErrors'
import { blueprintInstallationsFixture, blueprintsFixture } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

beforeAll(async () => {
  vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue(blueprintsFixture)
  vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
  vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([])
  await warmUpRoute({ path: '/app/blueprints' }, (wait) => screen.findAllByRole('button', { name: /details/i }, wait))
  vi.restoreAllMocks()
})

const mockDetail = {
  ...blueprintsFixture[0],
  minPlatformVersion: undefined,
  contentJson: undefined,
  hasCSharpScriptNodes: false,
  scriptNodeIds: [],
}

const communityDetail = {
  ...blueprintsFixture[2],
  minPlatformVersion: undefined,
  contentJson: undefined,
  hasCSharpScriptNodes: true,
  scriptNodeIds: ['script-node-1'],
}

const tamperedDetail = {
  ...blueprintsFixture[0],
  isTampered: true,
  minPlatformVersion: undefined,
  contentJson: undefined,
  hasCSharpScriptNodes: false,
  scriptNodeIds: [],
}

describe('BlueprintDetailDialog', () => {
  it('renders blueprint info when opened', async () => {
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue(blueprintsFixture)
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(mockDetail)

    const user = setupUser()
    await renderApp({ path: '/app/blueprints' })

    const detailButtons = await screen.findAllByRole('button', { name: /details/i }, { timeout: 10000 })
    await user.click(detailButtons[0])

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toBeInTheDocument()
    expect(within(dialog).getByText('Motion-triggered Lights')).toBeInTheDocument()
    expect(within(dialog).getByText(/By Reeve Team/)).toBeInTheDocument()
  })

  it('shows CSharpScript warning for community trust with script nodes', async () => {
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue([blueprintsFixture[2]])
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(communityDetail)

    const user = setupUser()
    await renderApp({ path: '/app/blueprints' })

    const detailButtons = await screen.findAllByRole('button', { name: /details/i }, { timeout: 10000 })
    await user.click(detailButtons[0])

    expect(
      await screen.findByText(/contains custom script nodes/i),
    ).toBeInTheDocument()
  })

  it('shows tampered warning and disables install button', async () => {
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue([blueprintsFixture[0]])
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(tamperedDetail)

    const user = setupUser()
    await renderApp({ path: '/app/blueprints' })

    const detailButtons = await screen.findAllByRole('button', { name: /details/i }, { timeout: 10000 })
    await user.click(detailButtons[0])

    expect(await screen.findByText(/checksum does not match/i)).toBeInTheDocument()

    await waitFor(() => {
      expect(screen.queryByRole('button', { name: /install/i })).not.toBeInTheDocument()
    })
  })

  it('shows one dialog at a time while installing and opens the installed workflow from Go to workflow', async () => {
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue([blueprintsFixture[0]])
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(mockDetail)
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [],
    })

    const user = setupUser()
    const { router } = await renderApp({ path: '/app/blueprints' })

    const detailButtons = await screen.findAllByRole('button', { name: /details/i }, { timeout: 10000 })
    await user.click(detailButtons[0])
    const details = await screen.findByRole('dialog')
    await user.click(within(details).getByRole('button', { name: /install/i }))

    const install = await screen.findByRole('dialog', { name: /install blueprint/i })
    await waitFor(() => expect(screen.getAllByRole('dialog', { hidden: true })).toHaveLength(1))
    await user.click(within(install).getByRole('button', { name: /^install$/i }))

    const goToWorkflow = await screen.findByRole('button', { name: /go to workflow/i })
    expect(screen.getAllByRole('dialog', { hidden: true })).toHaveLength(1)
    await user.click(goToWorkflow)

    await waitFor(() => {
      expect(router.state.location.pathname).toBe('/app/workflows')
      expect(new URLSearchParams(router.state.location.search).get('edit')).toBe('new-wf-id')
    })
  })

  it('asks for the script approval after an approval-required refusal of an update, retries with it, and drops the notice once updated', async () => {
    const updatable = { ...blueprintsFixture[1], minPlatformVersion: undefined, contentJson: undefined, hasCSharpScriptNodes: false, scriptNodeIds: [] }
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue([blueprintsFixture[1]])
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([blueprintInstallationsFixture[1]])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(updatable)
    const updateMock = vi.spyOn(apiClient.blueprints, 'updateInstallation')
      .mockRejectedValueOnce(new ApiError('Forbidden', 403, 'script_approval_required', { status: 403, errorCode: 'script_approval_required', scriptNodeIds: ['chosen'] }))
      .mockResolvedValueOnce({ requiresNewBindings: false, missingInputNames: [], updatedInstallation: null })

    const user = setupUser()
    await renderApp({ path: '/app/blueprints' })
    await user.click((await screen.findAllByRole('button', { name: /details/i }, { timeout: 10000 }))[0])
    const details = await screen.findByRole('dialog')
    await user.click(await within(details).findByRole('button', { name: /^update$/i }))

    expect(await within(details).findByText(/runs custom script nodes \(chosen\)/i)).toBeInTheDocument()
    const update = within(details).getByRole('button', { name: /^update$/i })
    expect(update).toBeDisabled()
    await user.click(within(details).getByRole('checkbox', { name: /approve their execution/i }))
    await user.click(update)

    await waitFor(() => expect(updateMock).toHaveBeenCalledTimes(2))
    expect(updateMock.mock.calls[0][1]).toBeUndefined()
    expect(updateMock.mock.calls[1][1]).toBe(true)
    await waitFor(() => expect(within(details).queryByText(/runs custom script nodes/i)).not.toBeInTheDocument())
    expect(within(details).queryByRole('checkbox', { name: /approve their execution/i })).not.toBeInTheDocument()
  })

  it('offers the update for an older installation when the newest one is up to date', async () => {
    const newest = { ...blueprintInstallationsFixture[1]!, installedVersion: '2.1.0' }
    const older = { ...blueprintInstallationsFixture[1]!, id: 'b2000000-0000-4000-8000-000000000009', installedVersion: '2.0.0' }
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue([blueprintsFixture[1]!])
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([newest, older])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({
      ...blueprintsFixture[1]!,
      installedVersion: '2.1.0',
      updateAvailable: false,
      minPlatformVersion: undefined,
      contentJson: undefined,
      hasCSharpScriptNodes: false,
      scriptNodeIds: [],
    })
    const update = vi.spyOn(apiClient.blueprints, 'updateInstallation')
      .mockResolvedValue({ requiresNewBindings: false, missingInputNames: [], updatedInstallation: null })

    const user = setupUser()
    await renderApp({ path: '/app/blueprints' })
    await user.click((await screen.findAllByRole('button', { name: /details/i }, { timeout: 10000 }))[0]!)
    const details = await screen.findByRole('dialog')

    expect(await within(details).findByText(/installed: 2\.0\.0/i)).toBeInTheDocument()
    await user.click(within(details).getByRole('button', { name: /^update$/i }))

    await waitFor(() => expect(update).toHaveBeenCalledWith(older.id, undefined, undefined))
  })
})
