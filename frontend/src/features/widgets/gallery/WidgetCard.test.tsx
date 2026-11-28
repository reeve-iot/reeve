import { screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { WidgetGalleryItem } from '../../../contracts/generated/dashboards'
import { render } from '../../../test/render'
import { WidgetCard } from './WidgetCard'

afterEach(() => {
  vi.restoreAllMocks()
})

const baseItem: WidgetGalleryItem = {
  widgetId: 'energy-flow',
  repositoryId: 'repo-1',
  repositoryName: 'Test Repo',
  trustLevel: 'Community',
  name: 'Energy Flow',
  version: '1.2.3',
  tags: ['energy', 'sankey'],
  author: 'Test Author',
  description: 'A beautiful energy flow visualisation.',
  isTampered: false,
  installedVersion: undefined,
  updateAvailable: false,
  category: 'Energy',
  screenshotUrl: undefined,
  installCount: 42,
  fetchedUtc: new Date().toISOString(),
}

describe('WidgetCard', () => {
  it('renders widget name and version', () => {
    render(<WidgetCard item={baseItem} onDetails={vi.fn()} />)

    expect(screen.getByText('Energy Flow')).toBeInTheDocument()
    expect(screen.getByText('v1.2.3')).toBeInTheDocument()
  })

  it('renders description', () => {
    render(<WidgetCard item={baseItem} onDetails={vi.fn()} />)

    expect(screen.getByText('A beautiful energy flow visualisation.')).toBeInTheDocument()
  })

  it('renders category chip', () => {
    render(<WidgetCard item={baseItem} onDetails={vi.fn()} />)

    expect(screen.getByText('Energy')).toBeInTheDocument()
  })

  it('renders install count', () => {
    render(<WidgetCard item={baseItem} onDetails={vi.fn()} />)

    expect(screen.getByText(/42 installs/)).toBeInTheDocument()
  })

  it('renders installed chip when installedVersion is set', () => {
    render(
      <WidgetCard
        item={{ ...baseItem, installedVersion: '1.2.3' }}
        onDetails={vi.fn()}
      />,
    )

    expect(screen.getByText('Installed')).toBeInTheDocument()
  })

  it('renders update available chip', () => {
    render(
      <WidgetCard
        item={{ ...baseItem, installedVersion: '1.0.0', updateAvailable: true }}
        onDetails={vi.fn()}
      />,
    )

    expect(screen.getByText('Update available')).toBeInTheDocument()
  })

  it('renders tampered chip', () => {
    render(
      <WidgetCard
        item={{ ...baseItem, isTampered: true }}
        onDetails={vi.fn()}
      />,
    )

    expect(screen.getByText('Tampered')).toBeInTheDocument()
  })

  it('renders placeholder when no screenshot', () => {
    render(<WidgetCard item={{ ...baseItem, screenshotUrl: undefined }} onDetails={vi.fn()} />)

    expect(screen.getByText('E')).toBeInTheDocument()
  })

  it('calls onDetails when Details button is clicked', async () => {
    const onDetails = vi.fn()
    const user = setupUser()
    render(<WidgetCard item={baseItem} onDetails={onDetails} />)

    await user.click(screen.getByRole('button', { name: /details/i }))

    expect(onDetails).toHaveBeenCalledOnce()
  })
})
