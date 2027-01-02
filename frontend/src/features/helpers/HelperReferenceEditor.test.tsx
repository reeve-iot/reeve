import { screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import type { Helper } from '../../contracts/helperContracts'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { expressionText } from '../../test/expressionField'
import { HelpersPage } from './HelpersPage'

const NOW = '2026-05-21T10:00:00Z'
const KITCHEN = 'a'.repeat(32)
const PANTRY = 'b'.repeat(32)
const ARMED = 'c'.repeat(32)
const GONE = 'd'.repeat(32)
const VACATION = 'e'.repeat(32)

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

function device(id: string, name: string, label: string, room: string | null = null) {
  return {
    name,
    label,
    description: room,
    reference: id,
    type: 'namespace',
    children: [{ name: 'sensor', type: 'namespace', children: [{ name: 'temperature', type: 'Number', children: null }] }],
  }
}

function stubApi(row: Helper, kitchenName = 'Kitchen', more: ReturnType<typeof device>[] = []) {
  const devices = [device(KITCHEN, kitchenName, kitchenName, 'Ground floor'), device(PANTRY, PANTRY, 'Lamp (Pantry)', 'Pantry'), ...more]
  vi.spyOn(apiClient.expressions, 'getContextSchema').mockResolvedValue({
    namespaces: [
      { name: 'device', type: 'namespace', children: devices },
      { name: 'deviceRaw', type: 'namespace', children: devices.map((d) => ({ ...d, type: 'Json?', children: null })) },
      {
        name: 'helper',
        type: 'namespace',
        children: [
          { name: ARMED, reference: ARMED, label: 'Kitchen → armed', type: 'Boolean', children: null },
          { name: 'vacation_mode', reference: VACATION, type: 'Boolean', description: 'Away from home', children: null },
        ],
      },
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
  const field = await screen.findByLabelText('expression body')
  await waitFor(() => expect(apiClient.expressions.getContextSchema).toHaveBeenCalled())
  return { user, field }
}

async function searchValues(user: ReturnType<typeof setupUser>, query: string) {
  const picker = screen.getByRole('combobox', { name: 'Insert value' })
  await waitFor(() => expect(picker).toBeEnabled())
  await user.clear(picker)
  await user.type(picker, query)
  return picker
}

const offered = () => screen.queryAllByRole('option').map((option) => option.textContent)

afterEach(() => {
  vi.restoreAllMocks()
})

describe('helper expression references', () => {
  it('inserts the id of the device picked by name', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await searchValues(user, 'kitchen → sensor')
    await user.click(await screen.findByRole('option', { name: /Kitchen → sensor\.temperature/ }))

    expect(expressionText(field)).toBe(`\${device.${KITCHEN}.sensor.temperature}`)
    expect(field).toHaveFocus()
    expect(screen.getByRole('combobox', { name: 'Insert value' })).toHaveValue('')
    expect(field).toHaveTextContent('${device.Kitchen.sensor.temperature}')
    expect(field).not.toHaveTextContent(KITCHEN)
  })

  it('finds a value by room and by property, and picks it with the keyboard', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await searchValues(user, 'ground floor')
    expect(offered()).toHaveLength(2)
    await searchValues(user, 'temperature')
    expect(offered()).toHaveLength(2)
    await searchValues(user, 'pantry')
    await user.keyboard('{ArrowDown}{Enter}')

    expect(expressionText(field)).toBe(`\${device.${PANTRY}.sensor.temperature}`)
  })

  it('combines words: a device or a room with a property, and a trailing space changes nothing', async () => {
    stubApi(helper())
    const { user } = await openEditor()

    await searchValues(user, 'kitchen temperature')
    expect(offered()).toEqual([expect.stringContaining('Kitchen → sensor.temperature')])
    await searchValues(user, 'floor temperature')
    expect(offered()).toEqual([expect.stringContaining('Kitchen → sensor.temperature')])
    await searchValues(user, 'floor ')
    expect(offered()).toHaveLength(2)
  })

  it('mounts a bounded list of a large home and still finds a device far down in it', async () => {
    const many = Array.from({ length: 150 }, (_, index) =>
      device(index.toString(16).padStart(32, '0'), `Plug ${index}`, `Plug ${index}`))
    stubApi(helper(), 'Kitchen', many)
    const { user, field } = await openEditor()

    const picker = await searchValues(user, 'plug')
    expect(offered()).toHaveLength(100)
    await user.clear(picker)
    await user.type(picker, 'Plug 149 → sensor')
    await user.click(await screen.findByRole('option', { name: /Plug 149 → sensor/ }))

    expect(expressionText(field)).toBe(`\${device.${(149).toString(16).padStart(32, '0')}.sensor.temperature}`)
  })

  it('inserts the id of a helper attached to a device', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await searchValues(user, 'armed')
    await user.click(await screen.findByRole('option', { name: /Kitchen → armed/ }))

    expect(expressionText(field)).toBe(`\${helper.${ARMED}}`)
  })

  it('inserts the id of a standalone helper and shows its name', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await searchValues(user, 'away from')
    await user.click(await screen.findByRole('option', { name: /vacation_mode/ }))

    expect(expressionText(field)).toBe(`\${helper.${VACATION}}`)
    expect(field).toHaveTextContent('${helper.vacation_mode}')
  })

  it('suggests a standalone helper by its name while typing', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await user.type(field, '${{helper.vac')
    await user.click(await screen.findByTestId('expression-autocomplete-item-vacation_mode'))

    expect(expressionText(field)).toBe(`\${helper.${VACATION}`)
  })

  it('names a standalone helper that an expression reads by id', async () => {
    stubApi(helper({ expressionBody: `\${helper.${VACATION}}`, dependencies: [`helper:${VACATION}`] }))
    const { field } = await openEditor()

    await waitFor(() => expect(field).toHaveTextContent('${helper.vacation_mode}'))
    expect(within(screen.getByRole('dialog')).getByText('vacation_mode', { selector: '.MuiChip-label' })).toBeInTheDocument()
  })

  it('finds a device by name while typing and writes its id', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await user.type(field, '${{device.Kit')
    await user.click(await screen.findByTestId('expression-autocomplete-item-Kitchen'))

    expect(expressionText(field)).toBe(`\${device.${KITCHEN}`)
  })

  it('writes the id for a device that was typed by hand before a suggestion is picked', async () => {
    stubApi(helper())
    const { user, field } = await openEditor()

    await user.type(field, '${{device.Kitchen.sen')
    await user.click(await screen.findByTestId('expression-autocomplete-item-sensor'))

    expect(expressionText(field)).toBe(`\${device.${KITCHEN}.sensor`)
  })

  it('tells two devices apart in the field and shows the current name of a renamed one', async () => {
    const body = `\${device.${KITCHEN}.sensor.temperature} > \${device.${PANTRY}.sensor.temperature}`
    stubApi(helper({ expressionBody: body }), 'Cellar')
    const update = vi.spyOn(apiClient.helpers, 'update').mockResolvedValue(helper({ expressionBody: body }))
    const { user, field } = await openEditor()

    await waitFor(() => expect(field).toHaveTextContent('${device.Cellar.sensor.temperature} > ${device.Lamp (Pantry).sensor.temperature}'))
    expect(expressionText(field)).toBe(body)
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(update).toHaveBeenCalled())
    expect(update.mock.calls[0]?.[1].expressionBody).toBe(body)
  })

  it('says a reference it cannot name is gone, keeps the id reachable, and names the dependencies and warnings', async () => {
    stubApi(helper({
      expressionBody: `\${deviceRaw.${GONE}}`,
      dependencies: [`deviceRaw:${GONE}`, `device:${KITCHEN}:sensor:temperature`],
      lastEvaluationStatus: 'UnresolvedReference',
      lastEvaluationDetail: `Unresolved: \${device.${KITCHEN}.sensor.temperature}`,
    }))
    const { field } = await openEditor()

    const gone = await within(field).findByText('a device that no longer exists or that you cannot view')
    expect(gone).toHaveAttribute('title', GONE)
    expect(gone).toHaveAttribute('tabindex', '0')
    expect(field).not.toHaveTextContent(GONE)
    const dialog = screen.getByRole('dialog')
    expect(within(dialog).getByTestId('helper-evaluation-warning')).toHaveTextContent('Kitchen → sensor.temperature')
    expect(within(dialog).getByText('Kitchen → sensor.temperature', { selector: '.MuiChip-label' })).toBeInTheDocument()
    expect(within(dialog).queryByText(new RegExp(KITCHEN), { selector: '.MuiChip-label' })).not.toBeInTheDocument()
    expect(screen.getByTestId('helper-row-too_warm')).not.toHaveTextContent(KITCHEN)
  })

  it('saves an expression that reads by name exactly as it was stored, and adds no result type', async () => {
    const body = '${device.Kitchen.sensor.temperature} > 22\n'
    stubApi(helper({ expressionBody: body }))
    const update = vi.spyOn(apiClient.helpers, 'update').mockResolvedValue(helper({ expressionBody: body }))
    const { user } = await openEditor()

    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(update).toHaveBeenCalled())
    expect(update.mock.calls[0]?.[1].expressionBody).toBe(body)
    expect(update.mock.calls[0]?.[1]).not.toHaveProperty('resultType')
  })
})
