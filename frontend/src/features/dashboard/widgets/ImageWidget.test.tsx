import { fireEvent, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { ImageWidget } from './ImageWidget'
import type { ImageWidget as ImageWidgetType } from '../types'

describe('ImageWidget', () => {
  it('renders image with provided URL', () => {
    const widget: ImageWidgetType = {
      id: 'widget-1',
      type: 'image',
      url: 'https://example.com/photo.jpg',
      label: 'My Photo',
    }

    render(<ImageWidget widget={widget} />)

    const img = screen.getByRole('img', { name: 'My Photo' })
    expect(img).toBeInTheDocument()
    expect(img).toHaveAttribute('src', 'https://example.com/photo.jpg')
  })

  it('uses default alt text when no label is provided', () => {
    const widget: ImageWidgetType = {
      id: 'widget-2',
      type: 'image',
      url: 'https://example.com/photo.jpg',
      label: null,
    }

    render(<ImageWidget widget={widget} />)

    const img = screen.getByRole('img', { name: 'Widget image' })
    expect(img).toBeInTheDocument()
  })

  it('shows placeholder when no URL provided', () => {
    const widget: ImageWidgetType = {
      id: 'widget-3',
      type: 'image',
      url: '',
      label: null,
    }

    render(<ImageWidget widget={widget} />)

    expect(screen.queryByRole('img')).not.toBeInTheDocument()
    expect(screen.getByText('No image configured. Edit widget to add a URL.')).toBeInTheDocument()
  })

  it('keeps the img element mounted and shows a message when the image fails to load', () => {
    const widget: ImageWidgetType = {
      id: 'widget-4',
      type: 'image',
      url: 'https://example.com/broken.jpg',
      label: 'Broken',
    }

    render(<ImageWidget widget={widget} />)

    const img = screen.getByRole('img', { name: 'Broken' })
    fireEvent.error(img)

    expect(screen.getByRole('img', { name: 'Broken' })).toHaveAttribute(
      'src',
      'https://example.com/broken.jpg',
    )
    expect(screen.getByText('Image failed to load')).toBeInTheDocument()
  })

  it('clears the failure state when the URL changes', () => {
    const widget: ImageWidgetType = {
      id: 'widget-5',
      type: 'image',
      url: 'https://example.com/broken.jpg',
      label: 'Pic',
    }

    const { rerender } = render(<ImageWidget widget={widget} />)
    fireEvent.error(screen.getByRole('img', { name: 'Pic' }))
    expect(screen.getByText('Image failed to load')).toBeInTheDocument()

    rerender(<ImageWidget widget={{ ...widget, url: 'https://example.com/good.jpg' }} />)

    expect(screen.queryByText('Image failed to load')).not.toBeInTheDocument()
    expect(screen.getByRole('img', { name: 'Pic' })).toHaveAttribute(
      'src',
      'https://example.com/good.jpg',
    )
  })
})
