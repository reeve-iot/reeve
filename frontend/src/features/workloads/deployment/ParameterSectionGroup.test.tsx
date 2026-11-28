import { render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { ParameterSectionGroup } from './ParameterSectionGroup'

describe('ParameterSectionGroup', () => {
  it('renders the title under a slugified test id', () => {
    render(
      <ParameterSectionGroup title="Thread radio (RCP)" divider={false}>
        <input data-testid="child" />
      </ParameterSectionGroup>,
    )

    const group = screen.getByTestId('workload-parameter-section-thread-radio-rcp')
    expect(group).toHaveTextContent('Thread radio (RCP)')
    expect(group).toContainElement(screen.getByTestId('child'))
  })

  it('exposes the group to assistive tech, labelled by the rendered title', () => {
    render(
      <ParameterSectionGroup title="Bluetooth" divider={false}>
        <input data-testid="child" />
      </ParameterSectionGroup>,
    )

    const group = screen.getByRole('group', { name: 'Bluetooth' })
    expect(group).toContainElement(screen.getByTestId('child'))
  })

  it('exposes the full title as a tooltip so a truncated heading stays readable', () => {
    const long = 'A section title far longer than the column it has to fit inside of'
    render(
      <ParameterSectionGroup title={long} divider={false}>
        <input />
      </ParameterSectionGroup>,
    )

    expect(screen.getByText(long)).toHaveAttribute('title', long)
  })

  it('gives two mounted groups distinct label ids so neither steals the other name', () => {
    render(
      <>
        <ParameterSectionGroup title="Bluetooth" divider={false}>
          <input />
        </ParameterSectionGroup>
        <ParameterSectionGroup title="Thread" divider={false}>
          <input />
        </ParameterSectionGroup>
      </>,
    )

    expect(screen.getByRole('group', { name: 'Bluetooth' })).toBeInTheDocument()
    expect(screen.getByRole('group', { name: 'Thread' })).toBeInTheDocument()
  })

  it('omits the divider for the first section and draws it for later ones', () => {
    const { rerender } = render(
      <ParameterSectionGroup title="First" divider={false}>
        <input />
      </ParameterSectionGroup>,
    )
    expect(screen.getByTestId('workload-parameter-section-first').querySelector('hr')).toBeNull()

    rerender(
      <ParameterSectionGroup title="Second" divider>
        <input />
      </ParameterSectionGroup>,
    )
    expect(screen.getByTestId('workload-parameter-section-second').querySelector('hr')).not.toBeNull()
  })
})
