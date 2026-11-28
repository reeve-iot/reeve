import { z } from 'zod'
import { guidSchema } from './primitives'
import {
  alertDeliveryResponseSchema as alertDeliveryResponseWireSchema,
  alertDeliverySettingsSchema as alertDeliverySettingsWireSchema,
  alertListResponseSchema as alertListResponseWireSchema,
  alertSchema as alertWireSchema,
  alertSuppressionSchema as alertSuppressionWireSchema,
} from './generated/ops'
import { deviceModelFindingSchema as deviceModelFindingWireSchema } from './generated/devices'

export const alertSeveritySchema = z.enum(['Info', 'Warning', 'Error', 'Critical'])
export const alertBoxSchema = z.enum(['PluginsAndWorkloads', 'Security', 'Cluster', 'AutomationsAndDevices'])
export const alertLifecycleSchema = z.enum(['Condition', 'Event'])
export const alertStateSchema = z.enum(['Open', 'Resolved'])
export const alertSuppressionModeSchema = z.enum(['Snoozed', 'Silenced'])
export const alertSubjectTypeSchema = z.enum(['Device', 'Automation', 'Scene', 'Workflow'])
export const alertSnoozeDurationSchema = z.enum(['1h', '1d', '7d'])
export const findingSeveritySchema = z.enum(['Warning', 'Error'])
export const findingObjectTypeSchema = z.enum(['device', 'automation', 'scene', 'workflow', 'babymonitor', 'utility-meter'])

export const alertSuppressionSchema = alertSuppressionWireSchema.extend({ mode: alertSuppressionModeSchema, severity: alertSeveritySchema })

export const alertSchema = alertWireSchema.extend({
  box: alertBoxSchema, lifecycle: alertLifecycleSchema, severity: alertSeveritySchema, state: alertStateSchema,
  suppressions: z.array(alertSuppressionSchema),
})

export const alertListResponseSchema = alertListResponseWireSchema.extend({ items: z.array(alertSchema) })

export const alertDeliverySettingsSchema = alertDeliverySettingsWireSchema.extend({ minSeverity: alertSeveritySchema })
export const alertDeliveryResponseSchema = alertDeliveryResponseWireSchema.extend({ settings: alertDeliverySettingsSchema })

export const deviceModelFindingSchema = deviceModelFindingWireSchema.extend({
  objectType: findingObjectTypeSchema,
  severity: findingSeveritySchema,
})

export const deviceModelFindingsChangedSchema = z.object({
  deviceId: guidSchema,
  objects: z.array(z.object({ objectType: findingObjectTypeSchema, objectId: guidSchema })),
})

export type AlertSeverity = z.infer<typeof alertSeveritySchema>
export type AlertBox = z.infer<typeof alertBoxSchema>
export type AlertState = z.infer<typeof alertStateSchema>
export type AlertSubjectType = z.infer<typeof alertSubjectTypeSchema>
export type AlertSuppressionMode = z.infer<typeof alertSuppressionModeSchema>
export type AlertSnoozeDuration = z.infer<typeof alertSnoozeDurationSchema>
export type FindingObjectType = z.infer<typeof findingObjectTypeSchema>
export type Alert = z.infer<typeof alertSchema>
export type AlertListResponse = z.infer<typeof alertListResponseSchema>
export type AlertDeliverySettings = z.infer<typeof alertDeliverySettingsSchema>
export type AlertDeliveryResponse = z.infer<typeof alertDeliveryResponseSchema>
export type DeviceModelFinding = z.infer<typeof deviceModelFindingSchema>
export type DeviceModelFindingsChanged = z.infer<typeof deviceModelFindingsChangedSchema>

export interface AlertListFilter {
  box?: AlertBox
  kind?: string
  boxId?: string
  minSeverity?: AlertSeverity
  maxSeverity?: AlertSeverity
  state?: AlertState
  needsAttention?: boolean
  suppressed?: boolean
  suppression?: AlertSuppressionMode
  subjectType?: AlertSubjectType
  subjectId?: string
  pluginInstanceId?: string
  limit?: number
  offset?: number
}
