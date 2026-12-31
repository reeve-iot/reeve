import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/apiErrors'
import { queryClient } from '../../lib/queryClient'
import { blueprintInstallationsFixture, blueprintsFixture } from '../../test/fixtures'
import { render } from '../../test/render'
import { BlueprintDetailDialog } from './BlueprintDetailDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const installation = { ...blueprintInstallationsFixture[0], installedVersion: '1.0.0' }

const scriptedCommunityDetail = {
  ...blueprintsFixture[0],
  version: '1.1.0',
  trustLevel: 'Community' as const,
  hasCSharpScriptNodes: true,
  scriptNodeIds: ['script'],
  updateAvailable: true,
  installedVersion: '1.0.0',
  minPlatformVersion: undefined,
  contentJson: undefined,
}

describe('update of a community blueprint with script nodes', () => {
  it('sends the approval flag only once the box is ticked', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(scriptedCommunityDetail)
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([installation])
    const update = vi.spyOn(apiClient.blueprints, 'updateInstallation').mockResolvedValue({
      requiresNewBindings: false,
      missingInputNames: [],
      updatedInstallation: installation,
    })

    render(
      <BlueprintDetailDialog
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        folders={[]}
      />,
    )

    const updateButton = await screen.findByRole('button', { name: /^update$/i })
    expect(updateButton).toBeDisabled()

    await user.click(screen.getByRole('checkbox', { name: /approve their execution/i }))
    expect(updateButton).toBeEnabled()
    await user.click(updateButton)

    await waitFor(() => expect(update).toHaveBeenCalledWith(installation.id, true, undefined))
  })

  it('offers no approval box for a verified blueprint', async () => {
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({
      ...scriptedCommunityDetail,
      trustLevel: 'Verified',
    })
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([installation])

    render(
      <BlueprintDetailDialog
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        folders={[]}
      />,
    )

    expect(await screen.findByRole('button', { name: /^update$/i })).toBeEnabled()
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument()
  })
})

describe('update of a blueprint whose workflow holds an unpublished draft', () => {
  it('asks to discard the draft after a draft refusal and retries with the confirmation', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({ ...scriptedCommunityDetail, trustLevel: 'Verified' })
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([installation])
    const update = vi.spyOn(apiClient.blueprints, 'updateInstallation')
      .mockRejectedValueOnce(new ApiError('Conflict', 409, 'draft_discard_required', { status: 409, errorCode: 'draft_discard_required' }))
      .mockResolvedValueOnce({ requiresNewBindings: false, missingInputNames: [], updatedInstallation: installation })

    render(
      <BlueprintDetailDialog
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        folders={[]}
      />,
    )

    await user.click(await screen.findByRole('button', { name: /^update$/i }))

    expect(await screen.findByText(/unpublished draft changes/i)).toBeInTheDocument()
    const updateButton = screen.getByRole('button', { name: /^update$/i })
    expect(updateButton).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /discard my draft/i }))
    await user.click(updateButton)

    await waitFor(() => expect(update).toHaveBeenCalledTimes(2))
    expect(update.mock.calls[0][2]).toBeUndefined()
    expect(update.mock.calls[1][2]).toBe(true)
  })
})
