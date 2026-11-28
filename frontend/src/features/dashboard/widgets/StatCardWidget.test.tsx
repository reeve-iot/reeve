import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { StatCardWidget } from './StatCardWidget'
import type { StatCardWidget as StatCardWidgetType } from '../types'

function buildWidget(overrides: Partial<StatCardWidgetType> = {}): StatCardWidgetType {
  return {
    id: 'widget-1',
    type: 'statCard',
    label: null,
    title: 'Temperature',
    value: '22.5',
    subtitle: 'Living Room',
    ...overrides,
  }
}

describe('StatCardWidget', () => {
  it('renders the title, value, and subtitle', () => {
    render(<StatCardWidget widget={buildWidget()} />)

    expect(screen.getByText('Temperature')).toBeInTheDocument()
    expect(screen.getByText('22.5')).toBeInTheDocument()
    expect(screen.getByText('Living Room')).toBeInTheDocument()
  })

  it('renders with empty subtitle', () => {
    render(<StatCardWidget widget={buildWidget({ subtitle: '' })} />)

    expect(screen.getByText('Temperature')).toBeInTheDocument()
    expect(screen.getByText('22.5')).toBeInTheDocument()
  })
})
