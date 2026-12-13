import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import type { WidgetGalleryItem, WidgetGalleryPage } from '../../../contracts/generated/dashboards'
import { renderApp, warmUpRoute } from '../../../test/render'

beforeAll(async () => {
  vi.spyOn(apiClient.widgets, 'listGallery').mockResolvedValue(
    makePage([
      makeItem({ widgetId: 'energy-flow', name: 'Energy Flow' }),
      makeItem({ widgetId: 'presence-map', name: 'Presence Map', category: 'Presence' }),
    ]),
  )
  await warmUpRoute({ path: '/app/widgets/gallery' }, (wait) => screen.findByText('Energy Flow', {}, wait))
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

function makeItem(overrides: Partial<WidgetGalleryItem> = {}): WidgetGalleryItem {
  return {
    widgetId: 'energy-flow',
    repositoryId: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee',
    repositoryName: 'Test Repo',
    trustLevel: 'Community',
    name: 'Energy Flow',
    version: '1.0.0',
    tags: [],
    description: 'Flow chart widget',
    isTampered: false,
    installedVersion: undefined,
    updateAvailable: false,
    category: 'Energy',
    screenshotUrl: undefined,
    installCount: 5,
    fetchedUtc: new Date().toISOString(),
    ...overrides,
  }
}

function makePage(items: WidgetGalleryItem[]): WidgetGalleryPage {
  return {
    items,
    totalCount: items.length,
    page: 1,
    pageSize: 30,
  }
}

describe('WidgetGalleryPage', () => {
  it('renders gallery cards for each widget', async () => {
    vi.spyOn(apiClient.widgets, 'listGallery').mockResolvedValue(
      makePage([
        makeItem({ widgetId: 'energy-flow', name: 'Energy Flow' }),
        makeItem({ widgetId: 'presence-map', name: 'Presence Map', category: 'Presence' }),
      ]),
    )

    await renderApp({ path: '/app/widgets/gallery' })

    expect(await screen.findByText('Energy Flow')).toBeInTheDocument()
    expect(await screen.findByText('Presence Map')).toBeInTheDocument()
    const cards = await screen.findAllByTestId('widget-card')
    expect(cards).toHaveLength(2)
  })

  it('passes category filter to listGallery when category is selected', async () => {
    const listSpy = vi.spyOn(apiClient.widgets, 'listGallery').mockResolvedValue(
      makePage([makeItem()]),
    )
    vi.spyOn(apiClient.widgets, 'getRepositories').mockResolvedValue([])

    const user = setupUser()
    await renderApp({ path: '/app/widgets/gallery' })

    await screen.findAllByTestId('widget-card')

    const allComboboxes = screen.getAllByRole('combobox')
    const categoryCombobox = allComboboxes[0]
    await user.click(categoryCombobox)
    const energyOption = await screen.findByRole('option', { name: /^energy$/i })
    await user.click(energyOption)

    await waitFor(() => {
      expect(listSpy).toHaveBeenCalledWith(
        expect.objectContaining({ category: 'energy' }),
        expect.anything(),
      )
    })
  })

  it('renders empty state message when no widgets found', async () => {
    vi.spyOn(apiClient.widgets, 'listGallery').mockResolvedValue(makePage([]))

    await renderApp({ path: '/app/widgets/gallery' })

    expect(await screen.findByText(/no widgets found/i)).toBeInTheDocument()
  })

  it('navigates to detail page when Details button is clicked', async () => {
    vi.spyOn(apiClient.widgets, 'listGallery').mockResolvedValue(
      makePage([makeItem({ widgetId: 'energy-flow', name: 'Energy Flow' })]),
    )
    vi.spyOn(apiClient.widgets, 'getGalleryDetail').mockResolvedValue({
      widgetId: 'energy-flow',
      repositoryId: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee',
      repositoryName: 'Test Repo',
      trustLevel: 'Community',
      name: 'Energy Flow',
      version: '1.0.0',
      tags: [],
      description: 'Flow chart',
      isTampered: false,
      installedVersion: undefined,
      updateAvailable: false,
      manifestJson: '{}',
      category: 'Energy',
      screenshotUrl: undefined,
      installCount: 5,
      fetchedUtc: new Date().toISOString(),
      minBackendVersion: undefined,
      changelogUrl: undefined,
      sourceUrl: undefined,
    })

    const user = setupUser()
    const { router } = await renderApp({ path: '/app/widgets/gallery' })

    const detailsBtn = await screen.findByRole('button', { name: /details/i })
    await user.click(detailsBtn)

    await waitFor(() => {
      expect(router.state.location.pathname).toContain('/widgets/gallery/')
    })
  })
})
