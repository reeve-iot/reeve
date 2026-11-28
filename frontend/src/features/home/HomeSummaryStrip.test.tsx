import { screen, within } from '@testing-library/react'
import { describe, expect, it } from 'vitest'

import { renderWithTheme } from '../../test/render'
import { HomeSummaryStrip } from './HomeSummaryStrip'
import type { HomeSummary } from './homeSummary'

function strip(openings: HomeSummary['openings']) {
  renderWithTheme(
    <HomeSummaryStrip summary={{ lights: null, temperature: null, powerWatts: null, openings }} />,
  )
  return within(screen.getByTestId('home-summary-card'))
}

describe('the openings card', () => {
  it('says where a single open contact is instead of repeating its name', () => {
    const card = strip({ openNames: ['Contact'], openRooms: ['Hall'] })

    expect(card.getByText('Contact open')).toBeInTheDocument()
    expect(card.getByText('Hall')).toBeInTheDocument()
    expect(card.getAllByText(/Contact/)).toHaveLength(1)
  })

  it('never repeats the name when the open contact has no room', () => {
    const card = strip({ openNames: ['Contact'], openRooms: [null] })

    expect(card.getByText('Contact open')).toBeInTheDocument()
    expect(card.getAllByText(/Contact/)).toHaveLength(1)
    expect(card.getByText('Door or window')).toBeInTheDocument()
  })

  it('tells several open contacts apart by name', () => {
    const card = strip({ openNames: ['Front door', 'Kitchen window'], openRooms: ['Hall', 'Kitchen'] })

    expect(card.getByText('2 open')).toBeInTheDocument()
    expect(card.getByText('Front door, Kitchen window')).toBeInTheDocument()
  })

  it('reports all closed', () => {
    const card = strip({ openNames: [], openRooms: [] })

    expect(card.getByText('All closed')).toBeInTheDocument()
  })
})
