import { deviceModelFindingsChangedSchema, type FindingObjectType } from '../../contracts/alertContracts'

export type FindingSource =
  | { deviceId: string }
  | { objectType: FindingObjectType; objectId: string }

export function findingPushAffects(source: FindingSource, payload: unknown): boolean {
  const parsed = deviceModelFindingsChangedSchema.safeParse(payload)
  if (!parsed.success) return true
  if ('deviceId' in source) return parsed.data.deviceId === source.deviceId
  return parsed.data.objects.some((item) => (item.objectType === source.objectType && item.objectId === source.objectId)
    || (source.objectType === 'automation' && item.objectType === 'workflow'))
}
