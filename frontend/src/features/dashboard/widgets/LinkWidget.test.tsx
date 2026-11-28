import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { LinkWidget } from './LinkWidget'
import type { LinkWidget as LinkWidgetType } from '../types'

describe('LinkWidget', () => {
  it('renders external link with correct href', () => {
    const widget: LinkWidgetType = {
      id: 'widget-1',
      type: 'link',
      href: 'https://example.com',
      external: true,
      label: 'Visit Example',
    }

    render(<LinkWidget widget={widget} />)

    const link = screen.getByRole('link', { name: /visit example/i })
    expect(link).toBeInTheDocument()
    expect(link).toHaveAttribute('href', 'https://example.com')
    expect(link).toHaveAttribute('target', '_blank')
    expect(link).toHaveAttribute('rel', 'noopener noreferrer')
  })

  it('shows label text on external link', () => {
    const widget: LinkWidgetType = {
      id: 'widget-2',
      type: 'link',
      href: 'https://example.com',
      external: true,
      label: 'My External Link',
    }

    render(<LinkWidget widget={widget} />)

    expect(screen.getByText('My External Link')).toBeInTheDocument()
  })

  it('shows default label when no label provided on external link', () => {
    const widget: LinkWidgetType = {
      id: 'widget-3',
      type: 'link',
      href: 'https://example.com',
      external: true,
      label: null,
    }

    render(<LinkWidget widget={widget} />)

    expect(screen.getByText('Visit link')).toBeInTheDocument()
  })

  it('renders internal link without target blank', () => {
    const widget: LinkWidgetType = {
      id: 'widget-4',
      type: 'link',
      href: '/app/devices',
      external: false,
      label: 'Go to Devices',
    }

    render(<LinkWidget widget={widget} />)

    const link = screen.getByRole('link', { name: /go to devices/i })
    expect(link).toBeInTheDocument()
    expect(link).not.toHaveAttribute('target', '_blank')
  })

  it('shows default label for internal link', () => {
    const widget: LinkWidgetType = {
      id: 'widget-5',
      type: 'link',
      href: '/app/devices',
      external: false,
      label: null,
    }

    render(<LinkWidget widget={widget} />)

    expect(screen.getByText('Go to page')).toBeInTheDocument()
  })

  it('renders an absolute URL with its real href even when external is unchecked', () => {
    const widget: LinkWidgetType = {
      id: 'widget-6',
      type: 'link',
      href: 'https://example.com',
      external: false,
      label: 'External Site',
    }

    render(<LinkWidget widget={widget} />)

    const link = screen.getByRole('link', { name: /external site/i })
    expect(link).toHaveAttribute('href', 'https://example.com')
    expect(link).not.toHaveAttribute('target')
  })

  it('renders non-http schemes (mailto) as plain anchors', () => {
    const widget: LinkWidgetType = {
      id: 'widget-7',
      type: 'link',
      href: 'mailto:hello@example.com',
      external: false,
      label: 'Email us',
    }

    render(<LinkWidget widget={widget} />)

    expect(screen.getByRole('link', { name: /email us/i })).toHaveAttribute(
      'href',
      'mailto:hello@example.com',
    )
  })
})
