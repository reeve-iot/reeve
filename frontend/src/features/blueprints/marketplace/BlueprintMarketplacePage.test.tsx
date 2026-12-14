import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { buildUser } from '../../../test/fixtures'
import {
  blueprintMarketplaceListFixture,
  blueprintRepositoriesFixture,
} from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'

beforeAll(async () => {
  vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue(blueprintMarketplaceListFixture)
  vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)
  await warmUpRoute(
    { path: '/app/blueprints/marketplace', user: userWithBlueprintsPermission },
    (wait) => screen.findByText('Motion-triggered Lights', {}, wait),
  )
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const userWithBlueprintsPermission = buildUser(['blueprints.install'])

describe('BlueprintMarketplacePage', () => {
  it('renders blueprint cards from marketplace API', async () => {
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue(blueprintMarketplaceListFixture)
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)

    await renderApp({ path: '/app/blueprints/marketplace', user: userWithBlueprintsPermission })

    expect(await screen.findByText('Motion-triggered Lights')).toBeInTheDocument()
    expect(await screen.findByText('Temperature Alert')).toBeInTheDocument()
  })

  it('shows empty state when no items', async () => {
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({
      items: [],
      totalCount: 0,
      page: 1,
      pageSize: 30,
    })
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])

    await renderApp({ path: '/app/blueprints/marketplace', user: userWithBlueprintsPermission })

    expect(await screen.findByText(/no blueprint repositories configured/i)).toBeInTheDocument()
  })

  it('passes search term to listMarketplace', async () => {
    const spy = vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({
      items: [],
      totalCount: 0,
      page: 1,
      pageSize: 30,
    })
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])

    const user = setupUser()
    await renderApp({ path: '/app/blueprints/marketplace', user: userWithBlueprintsPermission })

    const searchInput = await screen.findByPlaceholderText(/search name/i)
    await user.type(searchInput, 'motion')

    await waitFor(() => {
      expect(spy).toHaveBeenCalledWith(
        expect.objectContaining({ search: 'motion' }),
        expect.anything(),
      )
    })
  })

  it('shows pagination when totalCount exceeds pageSize', async () => {
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({
      items: blueprintMarketplaceListFixture.items,
      totalCount: 90,
      page: 1,
      pageSize: 30,
    })
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])

    await renderApp({ path: '/app/blueprints/marketplace', user: userWithBlueprintsPermission })

    await screen.findByText('Motion-triggered Lights')
    expect(screen.getByLabelText(/go to page 3/i)).toBeInTheDocument()
  })

  it('navigates to detail on "View details" click', async () => {
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue(blueprintMarketplaceListFixture)
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getMarketplaceDetail').mockResolvedValue({
      ...blueprintMarketplaceListFixture.items[0]!,
      changelog: null,
      contentJson: null,
      inputsSchemaJson: null,
    })

    const user = setupUser()
    const { router } = await renderApp({ path: '/app/blueprints/marketplace', user: userWithBlueprintsPermission })

    await screen.findByText('Motion-triggered Lights')
    const viewButtons = screen.getAllByRole('button', { name: /view details/i })
    await user.click(viewButtons[0]!)

    await waitFor(() => {
      expect(router.state.location.pathname).toContain('/app/blueprints/marketplace/')
    })
  })
})
