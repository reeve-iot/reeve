import { z } from 'zod'
import {
  matterBridgeDevicesResponseSchema as matterBridgeDevicesResponseWireSchema,
  matterBridgeExposableDeviceSchema as matterBridgeExposableDeviceWireSchema,
  updateMatterBridgeDeviceOnOffKindRequestSchema as updateMatterBridgeDeviceOnOffKindRequestWireSchema,
} from './generated/plugins'

export const MatterBridgeErrorCodes = {
  LinkBusy: 'MATTER_BRIDGE_LINK_BUSY',
  Unconfirmed: 'MATTER_BRIDGE_UNCONFIRMED',
} as const

export const matterBridgeOnOffKindSchema = z.enum(['light', 'plug', 'switch'])

export const matterBridgeExposableDeviceSchema = matterBridgeExposableDeviceWireSchema.extend({
  onOffKind: matterBridgeOnOffKindSchema.nullable().optional().default(null),
  autoOnOffKind: matterBridgeOnOffKindSchema.nullable().optional().default(null),
  pendingAutoOnOffKind: matterBridgeOnOffKindSchema.nullable().optional().default(null),
})

export const matterBridgeDevicesResponseSchema = matterBridgeDevicesResponseWireSchema.extend({
  devices: z.array(matterBridgeExposableDeviceSchema),
})

export const updateMatterBridgeDeviceOnOffKindRequestSchema = updateMatterBridgeDeviceOnOffKindRequestWireSchema.extend({
  onOffKind: matterBridgeOnOffKindSchema.nullable(),
})

export type MatterBridgeOnOffKind = z.infer<typeof matterBridgeOnOffKindSchema>
export type MatterBridgeExposableDevice = z.infer<typeof matterBridgeExposableDeviceSchema>
export type MatterBridgeDevicesResponse = z.infer<typeof matterBridgeDevicesResponseSchema>
export type UpdateMatterBridgeDeviceOnOffKindRequest = z.infer<typeof updateMatterBridgeDeviceOnOffKindRequestSchema>
