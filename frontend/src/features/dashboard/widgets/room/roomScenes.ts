import type { SceneResponse } from '../../../../contracts/generated/automations'

export interface RoomSceneRef {
  id: string
  name: string
  icon: string | null
  color: string | null
}

export function inferRoomScenes(scenes: SceneResponse[], roomDeviceIds: ReadonlySet<string>): RoomSceneRef[] {
  return scenes
    .filter((s) => s.isEnabled && s.actions.some((a) => roomDeviceIds.has(a.deviceId)))
    .map((s) => ({ id: s.id, name: s.name, icon: s.icon, color: s.color }))
}
