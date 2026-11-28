import { describe, expect, it } from 'vitest'
import {
  tariffPlanResponseSchema,
  tariffVariableResponseSchema,
  upsertTariffVariableRequestSchema,
} from './generated/dashboards'

const LIVE_CONSTANT = {
  id: '9faabe3f-83d4-49d7-94da-2e5b4aa211eb',
  tariffPlanId: '2825538d-fe8d-4872-9bb5-c55ee961f5b9',
  name: 'energia_czynna',
  kind: 'Constant',
  unit: 'zl/kWh',
  constantValue: 0.62,
  mappingConfigJson: null,
  rules: [],
}

const LIVE_MEASURED = {
  id: '3c1c9a24-0000-4000-8000-000000000001',
  tariffPlanId: '2825538d-fe8d-4872-9bb5-c55ee961f5b9',
  name: 'usage_kwh',
  kind: 'MeasuredUsage',
  unit: 'kWh',
  constantValue: null,
  mappingConfigJson: '{"meterId":"5cfa1560-4726-4529-98be-31fa3b194bd6"}',
  rules: [],
}

describe('tariffVariableResponseSchema', () => {
  it('parses the constantValue key the backend actually sends', () => {
    const parsed = tariffVariableResponseSchema.parse(LIVE_CONSTANT)
    expect(parsed.constantValue).toBe(0.62)
  })

  it('accepts a null constantValue for a non-constant kind', () => {
    expect(tariffVariableResponseSchema.parse(LIVE_MEASURED).constantValue).toBeNull()
  })

  it('parses a whole plan carrying variables', () => {
    const plan = {
      id: '2825538d-fe8d-4872-9bb5-c55ee961f5b9',
      name: 'energa',
      utilityType: 'Electricity',
      currency: 'PLN',
      validFrom: null,
      validTo: null,
      billingPeriodStartDay: 1,
      mode: 'AdvancedFormula',
      variables: [LIVE_CONSTANT, LIVE_MEASURED],
      formula: {
        id: '39e3af63-29a8-4bc4-823c-a550fa3fe1c5',
        tariffPlanId: '2825538d-fe8d-4872-9bb5-c55ee961f5b9',
        variableCostExpression: 'usage_kwh * energia_czynna',
        fixedCostExpression: '0',
      },
      components: [],
      createdAtUtc: '2026-08-06T12:58:18.745306+00:00',
      updatedAtUtc: '2026-08-06T12:58:18.745306+00:00',
    }

    expect(tariffPlanResponseSchema.parse(plan).variables).toHaveLength(2)
  })
})

describe('upsertTariffVariableRequestSchema', () => {
  it('carries the constant under the name the backend binds', () => {
    const parsed = upsertTariffVariableRequestSchema.parse({
      name: 'energia_czynna',
      kind: 'Constant',
      unit: 'zl/kWh',
      constantValue: 0.62,
      mappingConfigJson: null,
    })

    expect(parsed.constantValue).toBe(0.62)
    expect(parsed).not.toHaveProperty('value')
  })
})
