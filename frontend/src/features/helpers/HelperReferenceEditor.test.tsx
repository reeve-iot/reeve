import { screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import type { Helper } from '../../contracts/helperContracts'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { HelpersPage } from './HelpersPage'

const NOW = '2026-05-21T10:00:00Z'
const KITCHEN = 'a'.repeat(32)
const PANTRY = 'b'.repeat(32)
const ARMED = 'c'.repeat(32)
const GONE = 'd'.repeat(32)

function helper(overrides: Partial<Helper> = {}): Helper {
  return {
    id: '22222222-2222-4222-8222-222222222222',
    type: 'ExpressionDerived',
    name: 'too_warm',
    displayName: 'Too warm',
    valueJson: 'true',
    configJson: '{}',
    attachedToLogicalDeviceId: null,
    createdAtUtc: NOW,
    updatedAtUtc: NOW,
    expressionBody: '',
    resultType: 'Boolean',
    evaluationDebounceMs: 100,
    dependencies: [],
    lastEvaluationStatus: 'Ok',
    ...overrides,
  }
}

function device(id: string, name: string, label: string) {
  return {
    name,
    label,
    reference: id,
    type: 'namespace',
    children: [{ name: 'sensor', type: 'namespace', children: [{ name: 'temperature', type: 'Number', children: null }] }],
  }
}

function stubApi(row: Helper, kitchenName = 'Kitchen') {
  const devices = [device(KITCHEN, kitchenName, kitchenName), device(PANTRY, PANTRY, 'Lamp (Pantry)')]
  vi.spyOn(apiClient.expressions, 'getContextSchema').mockResolvedValue({
    namespaces: [
      { name: 'device', type: 'namespace', children: devices },
      { name: 'deviceRaw', type: 'namespace', children: devices.map((d) => ({ ...d, type: 'Json?', children: null })) },
      { name: 'helper', type: 'namespace', children: [{ name: ARMED, reference: ARMED, label: 'Kitchen → armed', type: 'Boolean', children: null }] },
    ],
  })
  vi.spyOn(apiClient.helpers, 'previewExpression').mockResolvedValue({ ok: true, value: true, type: 'Boolean', error: null })
  vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([row])
}

async function openEditor() {
  const user = setupUser()
  render(<HelpersPage />)
  const row = await screen.findByTestId('helper-row-too_warm')
  await user.click(within(row).getByRole('button', { name: /edit/i }))
  const field = await screen.findByLabelText<HTMLTextAreaElement>('expression body')
  await waitFor(() => expect(apiClient.expressions.getContextSchema).toHaveBeenCalled())
  return { user, field }
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('helper expression references', () => {
  it('inserts the id of the device picked by name', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await waitFor(() => expect(screen.getByTestId('expression-insert-value')).toBeEnabled())
    await user.click(screen.getByTestId('expression-insert-value'))
    await user.click(await screen.findByRole('menuitem', { name: /Kitchen → sensor\.temperature/ }))

    expect(field.value).toBe(`\${device.${KITCHEN}.sensor.temperature}`)
    expect(await screen.findByTestId('expression-legend')).toHaveTextContent('Kitchen → sensor.temperature')
  })

  it('inserts the id of a helper attached to a device', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await waitFor(() => expect(screen.getByTestId('expression-insert-value')).toBeEnabled())
    await user.click(screen.getByTestId('expression-insert-value'))
    await user.click(await screen.findByRole('menuitem', { name: /Kitchen → armed/ }))

    expect(field.value).toBe(`\${helper.${ARMED}}`)
  })

  it('finds a device by name while typing and writes its id', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await user.type(field, '${{device.Kit')
    await user.click(await screen.findByTestId('expression-autocomplete-item-Kitchen'))

    expect(field.value).toBe(`\${device.${KITCHEN}`)
  })

  it('writes the id for a device that was typed by hand before a suggestion is picked', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await user.type(field, '${{device.Kitchen.sen')
    await user.click(await screen.findByTestId('expression-autocomplete-item-sensor'))

    expect(field.value).toBe(`\${device.${KITCHEN}.sensor`)
  })

  it('tells two devices apart in the menu and shows the current name of a renamed one', async () => {
    stubApi(helper({ expressionBody: `\${device.${KITCHEN}.sensor.temperature} > \${device.${PANTRY}.sensor.temperature}` }), 'Cellar')
    await openEditor()

    const legend = await screen.findByTestId('expression-legend')
    expect(legend).toHaveTextContent('Cellar → sensor.temperature')
    expect(legend).toHaveTextContent('Lamp (Pantry) → sensor.temperature')
  })

  it('says the same for any id it cannot name, and shows no id in the dependency list or the warnings', async () => {
    stubApi(helper({
      expressionBody: `\${deviceRaw.${GONE}}`,
      dependencies: [`deviceRaw:${GONE}`, `device:${KITCHEN}:sensor:temperature`],
      lastEvaluationStatus: 'UnresolvedReference',
      lastEvaluationDetail: `Unresolved: \${device.${KITCHEN}.sensor.temperature}`,
    }))
    await openEditor()

    expect(await screen.findByTestId('expression-legend'))
      .toHaveTextContent('a device that no longer exists or that you cannot view → raw data')
    const dialog = screen.getByRole('dialog')
    expect(within(dialog).getByTestId('helper-evaluation-warning')).toHaveTextContent('Kitchen → sensor.temperature')
    expect(within(dialog).getByText('Kitchen → sensor.temperature', { selector: '.MuiChip-label' })).toBeInTheDocument()
    expect(within(dialog).queryByText(new RegExp(KITCHEN), { selector: '.MuiChip-label' })).not.toBeInTheDocument()
    expect(screen.getByTestId('helper-row-too_warm')).not.toHaveTextContent(KITCHEN)
  })

  it('saves an expression that reads by name exactly as it was stored, and adds no legend or result type', async () => {
    const body = '${device.Kitchen.sensor.temperature} > 22\n'
    stubApi(helper({ expressionBody: body }))
    const update = vi.spyOn(apiClient.helpers, 'update').mockResolvedValue(helper({ expressionBody: body }))
    const { user } = await openEditor()

    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(update).toHaveBeenCalled())
    expect(update.mock.calls[0]?.[1].expressionBody).toBe(body)
    expect(update.mock.calls[0]?.[1]).not.toHaveProperty('resultType')
    expect(screen.queryByTestId('expression-legend')).not.toBeInTheDocument()
  })
})
