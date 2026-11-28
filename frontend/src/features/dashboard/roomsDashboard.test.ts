import { describe, expect, it } from 'vitest'
import { dashboardDefinitionSchema } from '../../contracts/dashboardApi'
import { buildRoomsDashboard } from './roomsDashboard'

describe('buildRoomsDashboard', () => {
  const rooms = [
    { id: 'b', name: 'Kitchen', sortOrder: 1 },
    { id: 'a', name: 'Living room', sortOrder: 0 },
    { id: 'c', name: 'Attic', sortOrder: 1 },
  ]

  it('shows every room once, in household order with ties by name', () => {
    const { rootContainer } = buildRoomsDashboard(rooms)
    const ids = rootContainer.widgets.map((w) => (w.type === 'room' ? w.roomId : null))
    expect(ids).toEqual(['a', 'c', 'b'])
  })

  it('titles each panel with its room name so the panels can be told apart', () => {
    const labels = buildRoomsDashboard(rooms).rootContainer.widgets.map((w) => w.label)
    expect(labels).toEqual(['Living room', 'Attic', 'Kitchen'])
  })

  it('produces a definition the dashboard loader accepts', () => {
    expect(dashboardDefinitionSchema.safeParse(buildRoomsDashboard(rooms)).success).toBe(true)
  })

  it('puts every room in one leaf that flows into columns by the viewing width, so no width is baked in', () => {
    const { rootContainer } = buildRoomsDashboard(rooms)
    expect(rootContainer.layout).toBe('leaf')
    expect(rootContainer.flow).toBe('grid')
    expect(rootContainer.children).toEqual([])
    expect(rootContainer.widgets).toHaveLength(3)
  })

  it('keeps the grid flow when the loader reads the definition back', () => {
    const parsed = dashboardDefinitionSchema.parse(JSON.parse(JSON.stringify(buildRoomsDashboard(rooms))))
    expect(parsed.rootContainer.flow).toBe('grid')
  })

  it('gives each widget its own id', () => {
    const ids = buildRoomsDashboard(rooms).rootContainer.widgets.map((w) => w.id)
    expect(new Set(ids).size).toBe(3)
  })
})
