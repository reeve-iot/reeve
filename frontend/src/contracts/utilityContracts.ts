import { z } from 'zod'
import {
  createTariffPlanRequestSchema as createTariffPlanRequestWireSchema,
  updateTariffPlanRequestSchema as updateTariffPlanRequestWireSchema,
  upsertTariffComponentRequestSchema as upsertTariffComponentRequestWireSchema,
  upsertTariffVariableRequestSchema as upsertTariffVariableRequestWireSchema,
} from './generated/dashboards'

const billingPeriodStartDaySchema = z.number().int().min(1).max(28)

export const createTariffPlanRequestSchema = createTariffPlanRequestWireSchema.extend({
  billingPeriodStartDay: billingPeriodStartDaySchema,
})
export type CreateTariffPlanRequest = z.infer<typeof createTariffPlanRequestSchema>

export const updateTariffPlanRequestSchema = updateTariffPlanRequestWireSchema.extend({
  billingPeriodStartDay: billingPeriodStartDaySchema,
})
export type UpdateTariffPlanRequest = z.infer<typeof updateTariffPlanRequestSchema>

export const upsertTariffVariableRequestSchema = upsertTariffVariableRequestWireSchema.extend({
  name: upsertTariffVariableRequestWireSchema.shape.name.min(1),
})
export type UpsertTariffVariableRequest = z.infer<typeof upsertTariffVariableRequestSchema>

export const upsertTariffComponentRequestSchema = upsertTariffComponentRequestWireSchema.extend({
  name: upsertTariffComponentRequestWireSchema.shape.name.min(1),
})
export type UpsertTariffComponentRequest = z.infer<typeof upsertTariffComponentRequestSchema>
