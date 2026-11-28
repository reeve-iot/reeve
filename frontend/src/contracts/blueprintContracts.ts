import { z } from 'zod'
import { refuseDisagreeingSaveMembers } from './automationContracts'
import {
  blueprintDetailsSchema as blueprintDetailsWireSchema,
  blueprintInstallationSchema as blueprintInstallationWireSchema,
  blueprintRepositorySchema as blueprintRepositoryWireSchema,
  blueprintRollbackResponseSchema as blueprintRollbackResponseWireSchema,
  blueprintSummarySchema as blueprintSummaryWireSchema,
  installBlueprintResponseSchema as installBlueprintResponseWireSchema,
  updateBlueprintResultSchema as updateBlueprintResultWireSchema,
} from './generated/blueprints'
import type { CapabilityKind } from './capabilityAvailability'


export const blueprintTrustLevelSchema = z.enum(['Verified', 'Community', 'Local'])
export type BlueprintTrustLevel = z.infer<typeof blueprintTrustLevelSchema>
export const blueprintSyncStatusSchema = z.enum(['Success', 'Error', 'InProgress'])
export type BlueprintSyncStatus = z.infer<typeof blueprintSyncStatusSchema>
export const blueprintInstallationStatusSchema = z.enum(['Active', 'BindingError', 'Disabled'])
export type BlueprintInstallationStatus = z.infer<typeof blueprintInstallationStatusSchema>

export const blueprintRepositorySchema = blueprintRepositoryWireSchema.extend({
  lastSyncStatus: blueprintSyncStatusSchema,
  trustLevel: blueprintTrustLevelSchema,
})
export type BlueprintRepository = z.infer<typeof blueprintRepositorySchema>

export const blueprintSummarySchema = blueprintSummaryWireSchema.extend({ trustLevel: blueprintTrustLevelSchema })
export type BlueprintSummary = z.infer<typeof blueprintSummarySchema>

export const blueprintDetailsSchema = blueprintDetailsWireSchema.extend({ trustLevel: blueprintTrustLevelSchema })
export type BlueprintDetails = z.infer<typeof blueprintDetailsSchema>

export const blueprintInstallationSchema = blueprintInstallationWireSchema.extend({ status: blueprintInstallationStatusSchema })
export type BlueprintInstallation = z.infer<typeof blueprintInstallationSchema>

export const updateBlueprintResultSchema = updateBlueprintResultWireSchema.extend({
  updatedInstallation: blueprintInstallationSchema.nullable(),
})
export type UpdateBlueprintResult = z.infer<typeof updateBlueprintResultSchema>

export const installBlueprintResponseSchema = installBlueprintResponseWireSchema.superRefine(refuseDisagreeingSaveMembers)
export type InstallBlueprintResponse = z.infer<typeof installBlueprintResponseSchema>

export const blueprintRollbackResponseSchema = blueprintRollbackResponseWireSchema.superRefine(refuseDisagreeingSaveMembers)
export type BlueprintRollbackResponse = z.infer<typeof blueprintRollbackResponseSchema>




export type BlueprintSelectorType =
  | 'device'
  | 'capability'
  | 'room'
  | 'number'
  | 'time_range'
  | 'boolean'

export interface DeviceSelector {
  type: 'device'
  capability?: string
  deviceType?: string
}

export interface CapabilitySelector {
  type: 'capability'
  deviceInputName: string
  capabilityKinds?: CapabilityKind[]
}

export interface RoomSelector {
  type: 'room'
}

export interface NumberSelector {
  type: 'number'
  min?: number
  max?: number
  step?: number
  unit?: string
}

export interface TimeRangeSelector {
  type: 'time_range'
}

export interface BooleanSelector {
  type: 'boolean'
}

export type BlueprintSelector =
  | DeviceSelector
  | CapabilitySelector
  | RoomSelector
  | NumberSelector
  | TimeRangeSelector
  | BooleanSelector

export interface BlueprintInputDefinition {
  name: string
  label: string
  description?: string
  required?: boolean
  default?: BlueprintInputValue | null
  selector: BlueprintSelector
}

export interface TimeRangeValue {
  start: string
  end: string
}

export type BlueprintInputValue =
  | string
  | number
  | boolean
  | TimeRangeValue
  | null
