import type { SceneSummaryResponse } from '../../../../contracts/generated/automations'

export interface RoomSceneRef {
  id: string
  name: string
  icon: string | null
  color: string | null
}

export function inferRoomScenes(scenes: SceneSummaryResponse[], roomDeviceIds: ReadonlySet<string>): RoomSceneRef[] {
  return scenes
    .filter((s) => s.isEnabled && s.deviceIds.some((id) => roomDeviceIds.has(id)))
    .map((s) => ({ id: s.id, name: s.name, icon: s.icon, color: s.color }))
}
