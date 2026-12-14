import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { blueprintsFixture, blueprintRepositoriesFixture } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'

beforeAll(async () => {
  vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue(blueprintsFixture)
  vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)
  await warmUpRoute({ path: '/app/blueprints' }, (wait) => screen.findByText('Motion-triggered Lights', {}, wait))
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('BlueprintCatalogPage', () => {
  it('renders blueprint tiles', async () => {
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue(blueprintsFixture)
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)

    await renderApp({ path: '/app/blueprints' })

    expect(await screen.findByText('Motion-triggered Lights')).toBeInTheDocument()
    expect(await screen.findByText('Temperature Alert')).toBeInTheDocument()
    expect(await screen.findByText('Custom Scene Runner')).toBeInTheDocument()
  })

  it('shows update available badge', async () => {
    vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue(blueprintsFixture)
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)

    await renderApp({ path: '/app/blueprints' })

    expect(await screen.findByText('Update available')).toBeInTheDocument()
  })

  it('filters blueprints by trust level', async () => {
    const listSpy = vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue(blueprintsFixture)
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])

    const user = setupUser()
    await renderApp({ path: '/app/blueprints' })

    await screen.findByText('Motion-triggered Lights')

    const trustSelect = screen.getByRole('combobox', { name: /trust level/i })
    await user.click(trustSelect)

    const verifiedOption = await screen.findByRole('option', { name: 'Trusted' })
    await user.click(verifiedOption)

    await waitFor(() => {
      expect(listSpy).toHaveBeenCalledWith(
        expect.objectContaining({ trust: 'Verified' }),
        expect.anything(),
      )
    })
  })

  it('shows search input and passes search param', async () => {
    const listSpy = vi.spyOn(apiClient.blueprints, 'listBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])

    const user = setupUser()
    await renderApp({ path: '/app/blueprints' })

    const searchInput = await screen.findByPlaceholderText(/search blueprints/i)
    await user.type(searchInput, 'motion')

    await waitFor(() => {
      expect(listSpy).toHaveBeenCalledWith(
        expect.objectContaining({ search: 'motion' }),
        expect.anything(),
      )
    })
  })
})
