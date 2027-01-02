import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { server } from '../../test/server'
import { renderApp, warmUpRoute } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { queryClient } from '../../lib/queryClient'
import { HOME_LAYOUTS } from '../../test/homeLayouts'
import type {
  HistoricalSensorPreviewRequest,
  ScheduledCoefficientRuleResponse,
  TariffComponentResponse,
  TariffPlanResponse,
  TariffVariableResponse,
  UpsertScheduledCoefficientRuleRequest,
  UpsertTariffComponentRequest,
} from '../../contracts/generated/dashboards'
import { changesFrom } from '../../test/changes'

const PLAN_ID = '6f1c2b8e-3a4d-4c5e-8f60-718293a4b5c6'

function variable(id: string, name: string, kind: TariffVariableResponse['kind'], constantValue: number | null): TariffVariableResponse {
  return { id, tariffPlanId: PLAN_ID, name, kind, unit: null, constantValue, mappingConfigJson: null, rules: [] }
}

function simplePlan(): TariffPlanResponse {
  return {
    id: PLAN_ID,
    name: 'G11 electricity',
    utilityType: 'Electricity',
    currency: 'PLN',
    validFrom: null,
    validTo: null,
    billingPeriodStartDay: 1,
    mode: 'SimpleComponents',
    variables: [
      variable('00000000-0000-4000-8000-000000000001', 'usage_kwh', 'MeasuredUsage', null),
      variable('00000000-0000-4000-8000-000000000002', 'energy_rate', 'Constant', 1.1),
      variable('00000000-0000-4000-8000-000000000003', 'night_rate', 'ScheduledCoefficient', null),
      variable('00000000-0000-4000-8000-000000000004', 'days_in_period', 'BillingPeriodValue', null),
    ],
    formula: null,
    components: [],
    createdAtUtc: '2026-11-01T00:00:00+00:00',
    updatedAtUtc: '2026-11-01T00:00:00+00:00',
  }
}

let plan: TariffPlanResponse
let historicalRequests: HistoricalSensorPreviewRequest[]
let componentWrites: UpsertTariffComponentRequest[]

const methodNotAllowed = () =>
  HttpResponse.json({ title: 'Method Not Allowed', status: 405 }, { status: 405 })

function toComponent(id: string, body: UpsertTariffComponentRequest): TariffComponentResponse {
  return {
    id,
    tariffPlanId: PLAN_ID,
    name: body.name,
    componentType: body.componentType,
    usageVariableName: body.usageVariableName ?? null,
    rateVariableName: body.rateVariableName ?? null,
    fixedValue: body.fixedValue ?? null,
    unit: body.unit ?? null,
  }
}

function toRule(variableId: string, id: string, body: UpsertScheduledCoefficientRuleRequest): ScheduledCoefficientRuleResponse {
  return { id, tariffVariableId: variableId, ...body, validFrom: body.validFrom ?? null, validTo: body.validTo ?? null }
}

function useControllerRoutes() {
  const base = '/api/utility/tariffs/:id'
  server.use(
    http.get(base, () => HttpResponse.json(plan)),
    http.get('/api/utility/meters', () => HttpResponse.json([])),
    http.get('/api/home', () =>
      HttpResponse.json({
        id: 'cccccccc-3333-4333-8333-cccccccccccc',
        name: 'Home',
        latitude: 0,
        longitude: 0,
        radiusMeters: 100,
        timeZoneId: 'Pacific/Kiritimati',
        createdAtUtc: '2026-01-01T00:00:00Z',
        currency: 'PLN',
      }),
    ),
    http.post(`${base}/components`, async ({ request }) => {
      const body = (await request.json()) as UpsertTariffComponentRequest
      componentWrites.push(body)
      const created = toComponent(crypto.randomUUID(), body)
      plan = { ...plan, components: [...plan.components, created] }
      return HttpResponse.json(created)
    }),
    http.put(`${base}/components/:componentId`, async ({ params, request }) => {
      if (!plan.components.some((c) => c.id === params.componentId)) {
        return HttpResponse.json({ status: 404, detail: 'Tariff component not found' }, { status: 404 })
      }
      const body = (await request.json()) as UpsertTariffComponentRequest
      componentWrites.push(body)
      const updated = toComponent(String(params.componentId), body)
      plan = { ...plan, components: plan.components.map((c) => (c.id === updated.id ? updated : c)) }
      return HttpResponse.json(updated)
    }),
    http.delete(`${base}/components/:componentId`, ({ params }) => {
      plan = { ...plan, components: plan.components.filter((c) => c.id !== params.componentId) }
      return new HttpResponse(null, { status: 204 })
    }),
    http.all(`${base}/components`, methodNotAllowed),
    http.post(`${base}/variables/:variableId/rules`, async ({ params, request }) => {
      const rule = toRule(String(params.variableId), crypto.randomUUID(), (await request.json()) as UpsertScheduledCoefficientRuleRequest)
      plan = {
        ...plan,
        variables: plan.variables.map((v) => (v.id === params.variableId ? { ...v, rules: [...v.rules, rule] } : v)),
      }
      return HttpResponse.json(rule)
    }),
    http.all(`${base}/variables/:variableId/rules`, methodNotAllowed),
    http.post('/api/utility/preview/historical', async ({ request }) => {
      historicalRequests.push((await request.json()) as HistoricalSensorPreviewRequest)
      return HttpResponse.json({
        totalUsage: 120,
        unit: 'kWh',
        estimatedCost: 132,
        dataQuality: { warnings: ["No meter resolved for variable 'usage_kwh'. Using 0."], coveragePercentage: 100 },
      })
    }),
  )
}

async function openPlan() {
  await renderApp({ path: `/app/utility/tariffs/${PLAN_ID}` })
  await screen.findByRole('heading', { name: 'G11 electricity' })
}

async function choose(user: ReturnType<typeof setupUser>, combobox: string, option: string) {
  await user.click(screen.getByRole('combobox', { name: combobox }))
  await user.click(await screen.findByRole('option', { name: option }))
}

async function optionsOf(user: ReturnType<typeof setupUser>, combobox: string) {
  await user.click(screen.getByRole('combobox', { name: combobox }))
  const names = within(await screen.findByRole('listbox')).getAllByRole('option').map((o) => o.textContent)
  await user.keyboard('{Escape}')
  await waitFor(() => expect(screen.queryByRole('listbox')).not.toBeInTheDocument())
  return names
}

beforeAll(async () => {
  plan = simplePlan()
  useControllerRoutes()
  await warmUpRoute({ path: `/app/utility/tariffs/${PLAN_ID}` }, (wait) => screen.findByRole('heading', { name: 'G11 electricity' }, wait))
})

beforeEach(() => {
  queryClient.clear()
  plan = simplePlan()
  historicalRequests = []
  componentWrites = []
  useControllerRoutes()
})

afterEach(() => {
  queryClient.clear()
})

describe('Tariff plan settings', () => {
  it('shows the billing start day and edits it without touching the rest of the plan', async () => {
    plan = { ...simplePlan(), billingPeriodStartDay: 15, validFrom: '2026-01-01T00:00:00+00:00' }
    const updates: Array<Record<string, unknown>> = []
    server.use(
      http.put('/api/utility/tariffs/:id', async ({ request }) => {
        const body = (await request.json()) as Record<string, unknown>
        updates.push(body)
        plan = { ...plan, billingPeriodStartDay: Number(body.billingPeriodStartDay) }
        return HttpResponse.json(plan)
      }),
    )
    const user = setupUser()
    await openPlan()

    expect(screen.getByTestId('tariff-plan-settings')).toHaveTextContent('Billing period starts on day 15 of the month')

    await user.click(screen.getByRole('button', { name: 'Edit plan settings' }))
    const startDay = await screen.findByRole('spinbutton', { name: /start day/i })
    expect(startDay).toHaveValue(15)
    await user.clear(startDay)
    await user.type(startDay, '20')
    await changesFrom()('Tariff')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(screen.getByTestId('tariff-plan-settings')).toHaveTextContent('day 20 of the month'))
    expect(updates).toEqual([
      expect.objectContaining({
        name: 'G11 electricity',
        currency: 'PLN',
        mode: 'SimpleComponents',
        billingPeriodStartDay: 20,
        validFrom: '2026-01-01T00:00:00+00:00',
      }),
    ])
  })

  it('keeps the edited values and shows the reason in the dialog when the save is refused', async () => {
    plan = { ...simplePlan(), billingPeriodStartDay: 15 }
    server.use(
      http.put('/api/utility/tariffs/:id', () =>
        HttpResponse.json({ status: 400, detail: 'Billing start day must be between 1 and 28.' }, { status: 400 }),
      ),
    )
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('button', { name: 'Edit plan settings' }))
    const startDay = await screen.findByRole('spinbutton', { name: /start day/i })
    await user.clear(startDay)
    await user.type(startDay, '20')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    const dialog = screen.getByRole('dialog')
    expect(await within(dialog).findByText(/The plan settings were not saved/)).toBeInTheDocument()
    expect(within(dialog).getByRole('spinbutton', { name: /start day/i })).toHaveValue(20)
    expect(screen.getByTestId('tariff-plan-settings')).toHaveTextContent('day 15 of the month')
  })
})

describe('Tariff plan in simple-components mode', () => {
  it('adds, edits and removes a component through the routes the server has', async () => {
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('button', { name: 'Add component' }))
    await user.type(await screen.findByRole('textbox', { name: /component name/i }), 'Energy')
    await choose(user, 'Usage variable', 'usage_kwh')
    await choose(user, 'Rate variable', 'energy_rate')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await changesFrom()('Tariff')
    expect(await screen.findByText('usage_kwh * energy_rate')).toBeInTheDocument()
    expect(plan.components).toHaveLength(1)
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: 'Edit component Energy' }))
    const name = await screen.findByRole('textbox', { name: /component name/i })
    await user.clear(name)
    await user.type(name, 'Active energy')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await changesFrom()('Tariff')
    expect(await screen.findByRole('button', { name: 'Edit component Active energy' })).toBeInTheDocument()
    expect(plan.components.map((c) => c.name)).toEqual(['Active energy'])
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: 'Delete component Active energy' }))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Delete' }))

    await changesFrom()('Tariff')
    expect(await screen.findByText('No cost components defined.')).toBeInTheDocument()
    expect(plan.components).toEqual([])
  })

  it('offers measured usage as usage and a rate of the matching kind as rate', async () => {
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('button', { name: 'Add component' }))
    await screen.findByRole('heading', { name: 'Add component' })

    expect(await optionsOf(user, 'Usage variable')).toEqual(['Select variable...', 'usage_kwh'])
    expect(await optionsOf(user, 'Rate variable')).toEqual(['Select variable...', 'energy_rate'])

    await choose(user, 'Component type', 'Per unit used, by time of day')

    expect(await optionsOf(user, 'Usage variable')).toEqual(['Select variable...', 'usage_kwh'])
    expect(await optionsOf(user, 'Rate variable')).toEqual(['Select variable...', 'energy_rate', 'night_rate'])
  })

  it('refuses a per-unit component with no usage or no rate picked', async () => {
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('button', { name: 'Add component' }))
    await user.type(await screen.findByRole('textbox', { name: /component name/i }), 'Energy')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Pick a measured-usage variable')).toBeInTheDocument()
    expect(screen.getByText('Pick a fixed-value rate')).toBeInTheDocument()
    await choose(user, 'Usage variable', 'usage_kwh')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Pick a fixed-value rate')).toBeInTheDocument()
    expect(componentWrites).toEqual([])
  })

  it('keeps a stored usage and rate outside the offered roles when only the name changes', async () => {
    plan = {
      ...plan,
      components: [
        {
          id: '00000000-0000-4000-8000-0000000000c1',
          tariffPlanId: PLAN_ID,
          name: 'Odd pairing',
          componentType: 'PerUsage',
          usageVariableName: 'energy_rate',
          rateVariableName: 'night_rate',
          fixedValue: null,
          unit: null,
        },
      ],
    }
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('button', { name: 'Edit component Odd pairing' }))
    const name = await screen.findByRole('textbox', { name: /component name/i })
    expect(screen.getByRole('combobox', { name: 'Usage variable' })).toHaveTextContent('energy_rate')
    expect(screen.getByRole('combobox', { name: 'Rate variable' })).toHaveTextContent('night_rate')
    await user.clear(name)
    await user.type(name, 'Renamed')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(componentWrites).toHaveLength(1))
    expect(componentWrites[0]).toMatchObject({ name: 'Renamed', usageVariableName: 'energy_rate', rateVariableName: 'night_rate' })
  })

  it('refuses a stored rate the time-of-day type cannot price after the type is switched', async () => {
    plan = {
      ...plan,
      components: [
        {
          id: '00000000-0000-4000-8000-0000000000c2',
          tariffPlanId: PLAN_ID,
          name: 'Energy',
          componentType: 'PerUsage',
          usageVariableName: 'energy_rate',
          rateVariableName: 'energy_rate',
          fixedValue: null,
          unit: null,
        },
      ],
    }
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('button', { name: 'Edit component Energy' }))
    await screen.findByRole('heading', { name: 'Edit component' })
    await choose(user, 'Component type', 'Per unit used, by time of day')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Pick a measured-usage variable')).toBeInTheDocument()
    expect(componentWrites).toEqual([])
  })

  it('shows the reason the server gives when it refuses a component', async () => {
    server.use(
      http.post('/api/utility/tariffs/:id/components', () =>
        HttpResponse.json(
          { title: 'Bad Request', status: 400, detail: 'Tariff rate must not be negative.' },
          { status: 400 },
        ),
      ),
    )
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('button', { name: 'Add component' }))
    await user.type(await screen.findByRole('textbox', { name: /component name/i }), 'Energy')
    await choose(user, 'Usage variable', 'usage_kwh')
    await choose(user, 'Rate variable', 'energy_rate')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Could not save the component: Tariff rate must not be negative.')
    expect(alert).not.toHaveTextContent('Bad Request')
  })

  it('adds a time-of-day rule through the route the server has', async () => {
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('tab', { name: 'Variables' }))
    await user.click(await screen.findByRole('button', { name: 'Manage rules' }))
    await user.click(await screen.findByRole('button', { name: 'Add rule' }))
    await screen.findByRole('heading', { name: 'Add rule' })
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(plan.variables.find((v) => v.name === 'night_rate')?.rules).toHaveLength(1))
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('previews the plan against recorded usage with the server evaluator', async () => {
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('tab', { name: 'Preview & test' }))
    await user.click(await screen.findByRole('button', { name: 'Calculate from recorded usage' }))

    expect(await screen.findByText('PLN 132.00')).toBeInTheDocument()
    expect(screen.getByText(/No meter resolved for variable 'usage_kwh'/)).toBeInTheDocument()
    expect(historicalRequests).toHaveLength(1)
    expect(historicalRequests[0]).toMatchObject({ tariffPlanId: PLAN_ID, wholeHome: true })
    expect(Date.parse(historicalRequests[0].fromUtc)).toBeLessThan(Date.parse(historicalRequests[0].toUtc))
  })

  it("starts the preview period at midnight in the home's time zone", async () => {
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('tab', { name: 'Preview & test' }))
    expect(await screen.findByText(/home's time zone, Pacific\/Kiritimati/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Calculate from recorded usage' }))

    await waitFor(() => expect(historicalRequests).toHaveLength(1))
    const from = new Date(historicalRequests[0].fromUtc)
    expect([from.getUTCHours(), from.getUTCMinutes()]).toEqual([10, 0])
  })

  it.each(HOME_LAYOUTS)('previews the use of $name and says what it is', async (layout) => {
    server.use(
      http.post('/api/utility/preview/historical', () =>
        HttpResponse.json({
          totalUsage: layout.total,
          unit: 'kWh',
          estimatedCost: 12,
          dataQuality: { warnings: [], coveragePercentage: 100 },
          basis: layout.basis,
          silentMeters: layout.silent,
        }),
      ),
    )
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('tab', { name: 'Preview & test' }))
    await user.click(await screen.findByRole('button', { name: 'Calculate from recorded usage' }))

    expect(await screen.findByText(`${layout.total} kWh`)).toBeInTheDocument()
    if (layout.shortfall === null) expect(screen.queryByText(/approximate|incomplete/)).not.toBeInTheDocument()
    else expect(screen.getByText(layout.shortfall)).toBeInTheDocument()
  })

  it('says no meter was counted instead of showing a usage in a made-up unit', async () => {
    server.use(
      http.post('/api/utility/preview/historical', () =>
        HttpResponse.json({
          totalUsage: 0,
          unit: null,
          estimatedCost: 12,
          dataQuality: {
            warnings: ['No electricity meter in the selection counts in calculations, so the usage is 0.'],
            coveragePercentage: 0,
          },
        }),
      ),
    )
    const user = setupUser()
    await openPlan()

    await user.click(screen.getByRole('tab', { name: 'Preview & test' }))
    await user.click(await screen.findByRole('button', { name: 'Calculate from recorded usage' }))

    expect(await screen.findByText('No meter counted')).toBeInTheDocument()
    expect(screen.getByText(/No electricity meter in the selection counts in calculations/)).toBeInTheDocument()
    expect(screen.queryByText(/kWh/)).not.toBeInTheDocument()
  })
})
