import type { DashboardDefinition, Widget } from './types'

export interface RoomRef {
  id: string
  name: string
  sortOrder: number
}

export const ROOMS_DASHBOARD_NAME = 'My home'

export function buildRoomsDashboard(rooms: readonly RoomRef[]): DashboardDefinition {
  const ordered = [...rooms].sort((a, b) => a.sortOrder - b.sortOrder || a.name.localeCompare(b.name))
  const widgets: Widget[] = ordered.map((room) => ({
    id: crypto.randomUUID(),
    type: 'room',
    label: room.name,
    roomId: room.id,
  }))
  return {
    version: 1,
    rootContainer: { id: crypto.randomUUID(), layout: 'leaf', flow: 'grid', sizes: [], children: [], widgets },
  }
}
