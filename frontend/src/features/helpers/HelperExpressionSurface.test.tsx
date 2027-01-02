import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import type { Helper } from '../../contracts/helperContracts'
import { render } from '../../test/render'
import { HelpersPage } from './HelpersPage'

const NOW = '2026-05-21T10:00:00Z'

function makeExpressionHelper(overrides: Partial<Helper> = {}): Helper {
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
    expressionBody: '${device.kitchen.temperature} > 22',
    evaluationDebounceMs: 100,
    dependencies: ['device:kitchen:temperature'],
    lastEvaluationStatus: 'Ok',
    ...overrides,
  }
}

function stubSchema() {
  return vi.spyOn(apiClient.expressions, 'getContextSchema').mockResolvedValue({
    namespaces: [
      {
        name: 'device',
        type: 'namespace',
        children: [
          { name: 'kitchen', type: 'namespace', children: [{ name: 'temperature', type: 'Number', children: null }] },
        ],
      },
      { name: 'helper', type: 'namespace', children: [{ name: 'vacation_mode', type: 'Boolean', children: null }] },
      { name: 'now', type: 'DateTime', children: [{ name: 'hour', type: 'Number', children: null }] },
    ],
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('expression helper surface', () => {
  it('shows a warning on the list when the expression stopped resolving', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([
      makeExpressionHelper({
        lastEvaluationStatus: 'UnresolvedReference',
        lastEvaluationDetail: 'Unresolved: ${device.kitchen.temperature}',
      }),
    ])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    expect(within(row).getByTestId('helper-broken-too_warm')).toBeInTheDocument()
    expect(row).toHaveTextContent('Unresolved: ${device.kitchen.temperature}')
    expect(row).toHaveTextContent('Current value: true')
  })

  it('shows no warning for a healthy expression helper', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper()])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    expect(within(row).queryByTestId('helper-broken-too_warm')).not.toBeInTheDocument()
  })

  it('explains the broken reference inside the edit dialog', async () => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([
      makeExpressionHelper({
        lastEvaluationStatus: 'UnresolvedReference',
        lastEvaluationDetail: 'Unresolved: ${device.kitchen.temperature}',
      }),
    ])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    const warning = await screen.findByTestId('helper-evaluation-warning')
    expect(warning).toHaveTextContent('no longer resolves')
    expect(warning).toHaveTextContent('${device.kitchen.temperature}')
  })

  it('asks for the helper-scoped schema, not the workflow one', async () => {
    const user = setupUser()
    const schema = stubSchema()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper()])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    await waitFor(() => expect(schema).toHaveBeenCalled())
    expect(schema.mock.calls[0][0]).toBe('helper')
  })

  it('previews through the helper endpoint, so a device reference is not graded null', async () => {
    const user = setupUser()
    stubSchema()
    const preview = vi.spyOn(apiClient.helpers, 'previewExpression').mockResolvedValue({
      ok: true,
      value: true,
      type: 'Boolean',
      error: null,
    })
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper()])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    await waitFor(() => expect(preview).toHaveBeenCalled())
    expect(preview.mock.calls[0][0]).toBe('${device.kitchen.temperature} > 22')

    const rendered = await screen.findByTestId('expression-preview')
    await waitFor(() => expect(rendered).toHaveTextContent('Boolean'))
  })

  it('shows a Json helper value as its JSON text, not a type name', async () => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'previewExpression').mockResolvedValue({
      ok: true,
      value: { room: 'Kuchnia', lights: [true, false] },
      type: 'Json',
      error: null,
    })
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper()])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    const rendered = await screen.findByTestId('expression-preview')
    await waitFor(() => expect(rendered).toHaveTextContent('evaluates to: {"room":"Kuchnia","lights":[true,false]} (Json)'))
    expect(rendered).not.toHaveTextContent('[object Object]')
  })

  it.each([
    [7, 1],
    [null, 0],
  ])('marks the position of a preview error only when there is one (%s)', async (position, marks) => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'previewExpression').mockResolvedValue({
      ok: false,
      value: null,
      type: null,
      error: { message: 'No device is named \'kitchn\'.', position, suggestion: null },
    })
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper()])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    const rendered = await screen.findByTestId('expression-preview')
    await waitFor(() => expect(rendered).toHaveTextContent('No device is named \'kitchn\'.'))
    const field = await screen.findByLabelText('expression body')
    await waitFor(() => expect(field.querySelectorAll('.cm-problem')).toHaveLength(marks))
  })

  it('suggests the operator’s own device names while typing', async () => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper({ expressionBody: '' })])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    const field = await screen.findByLabelText('expression body')
    await user.type(field, '${{device.')

    expect(await screen.findByTestId('expression-autocomplete-item-kitchen')).toBeInTheDocument()
  })
})
