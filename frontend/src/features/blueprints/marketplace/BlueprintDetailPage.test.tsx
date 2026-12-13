import { screen, waitFor } from '@testing-library/react'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { buildUser, blueprintMarketplaceDetailFixture } from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'

beforeAll(async () => {
  vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockResolvedValue(blueprintMarketplaceDetailFixture)
  await warmUpRoute(
    { path: detailPath, user: userWithBlueprintsPermission },
    (wait) => screen.findByText('Motion-triggered Lights', {}, wait),
  )
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const repoId = 'b1000000-0000-4000-8000-000000000001'
const slug = 'motion-lights'
const detailPath = `/app/blueprints/marketplace/${repoId}/${slug}`
const userWithBlueprintsPermission = buildUser(['blueprints.install'])

describe('BlueprintDetailPage', () => {
  it('renders blueprint name, version, author and tags', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockResolvedValue(blueprintMarketplaceDetailFixture)

    await renderApp({ path: detailPath, user: userWithBlueprintsPermission })

    expect(await screen.findByText('Motion-triggered Lights')).toBeInTheDocument()
    expect(screen.getByText(/version 1\.0\.0/i)).toBeInTheDocument()
    expect(screen.getByText(/Reeve Team/i)).toBeInTheDocument()
  })

  it('renders changelog when present', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockResolvedValue({
      ...blueprintMarketplaceDetailFixture,
      changelog: 'Initial release.',
    })

    await renderApp({ path: detailPath, user: userWithBlueprintsPermission })

    expect(await screen.findByText('Changelog')).toBeInTheDocument()
    expect(screen.getByText('Initial release.')).toBeInTheDocument()
  })

  it('renders "no workflow graph" placeholder when contentJson is null', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockResolvedValue({
      ...blueprintMarketplaceDetailFixture,
      contentJson: null,
    })

    await renderApp({ path: detailPath, user: userWithBlueprintsPermission })

    expect(await screen.findByText(/no workflow graph/i)).toBeInTheDocument()
  })

  it('draws the workflow parameters the blueprint content carries on the graph preview', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockResolvedValue({
      ...blueprintMarketplaceDetailFixture,
      contentJson: JSON.stringify({
        definitionJson: JSON.stringify({ nodes: [], edges: [] }),
        inputParametersJson: JSON.stringify([{ name: 'Room', displayName: 'Room', type: 'String', isRequired: true }]),
        outputParametersJson: '[]',
      }),
    })

    await renderApp({ path: detailPath, user: userWithBlueprintsPermission })

    expect(await screen.findByTestId(`workflow-port-label-${WORKFLOW_INPUT_NODE_ID}-output-Room`)).toBeInTheDocument()
  })

  it('opens install dialog on Install button click', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockResolvedValue(blueprintMarketplaceDetailFixture)

    const user = setupUser()
    await renderApp({ path: detailPath, user: userWithBlueprintsPermission })

    await screen.findByText('Motion-triggered Lights')
    await user.click(screen.getByRole('button', { name: /^install$/i }))

    await waitFor(() => {
      expect(screen.getByRole('dialog')).toBeInTheDocument()
    })
  })

  it('shows error alert when detail fetch fails', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockRejectedValue(new Error('network error'))

    await renderApp({ path: detailPath, user: userWithBlueprintsPermission })

    expect(await screen.findByText(/failed to load blueprint details/i)).toBeInTheDocument()
  })
})
