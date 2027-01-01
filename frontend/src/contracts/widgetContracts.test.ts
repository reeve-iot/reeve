import { describe, expect, it } from 'vitest'
import { widgetSdkRefusal } from '../features/widgets/widgetSdk'
import { installedWidgetChoiceSchema, widgetGalleryPageSchema } from './generated/dashboards'

const choice = {
  installationId: '11111111-1111-4111-8111-111111111111',
  repositoryId: '22222222-2222-4222-8222-222222222222',
  widgetId: 'light-group',
  displayName: 'Room Light Group',
  installedVersion: '1.0.0',
}

const galleryItem = {
  widgetId: 'light-group',
  repositoryId: choice.repositoryId,
  repositoryName: 'Test Repo',
  trustLevel: 'Community',
  name: 'Room Light Group',
  version: '1.0.0',
  tags: [],
  author: null,
  description: null,
  isTampered: false,
  installedVersion: null,
  updateAvailable: false,
  category: null,
  screenshotUrl: null,
  installCount: 0,
  fetchedUtc: '2026-05-21T10:00:00+00:00',
  origin: 'standalone',
  yanked: false,
  installedYanked: false,
}

describe('widget lists from a backend that writes no SDK verdict', () => {
  it('loads the installed widget choices and reads no verdict as fitting', () => {
    const parsed = installedWidgetChoiceSchema.array().parse([choice])

    expect(widgetSdkRefusal(parsed[0].sdkCompatibility)).toBeNull()
  })

  it('loads the gallery page and reads no verdict as fitting', () => {
    const parsed = widgetGalleryPageSchema.parse({ items: [galleryItem], totalCount: 1, page: 1, pageSize: 30 })

    expect(widgetSdkRefusal(parsed.items[0].sdkCompatibility)).toBeNull()
  })
})
