import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { type Helper, HELPER_RESULT_TYPES } from '../../contracts/helperContracts'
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
    expressionBody: '${device.kitchen.sensor.temperature} > 22',
    evaluationDebounceMs: 100,
    dependencies: ['device:kitchen:sensor:temperature'],
    resultType: 'Boolean',
    lastEvaluationStatus: 'Ok',
    ...overrides,
  }
}

function stubSchema() {
  return vi.spyOn(apiClient.expressions, 'getContextSchema').mockResolvedValue({ namespaces: [] })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('helper result type', () => {
  it('offers scalars and collections of scalars, nullable or not, and never Json', () => {
    expect(HELPER_RESULT_TYPES).toContain('Int')
    expect(HELPER_RESULT_TYPES).toContain('DateTime?')
    expect(HELPER_RESULT_TYPES).toContain('Collection<String>')
    expect(HELPER_RESULT_TYPES).toContain('Collection<Number>?')
    expect(HELPER_RESULT_TYPES.some((term) => term.includes('Json'))).toBe(false)
    expect(HELPER_RESULT_TYPES).toHaveLength(20)
  })

  it('refuses to create an expression helper until a result type is chosen, then sends it', async () => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])
    const create = vi.spyOn(apiClient.helpers, 'create').mockResolvedValue(makeExpressionHelper())

    render(<HelpersPage />)
    await user.click(await screen.findByTestId('create-helper-button'))
    await screen.findByRole('heading', { name: /Create helper/i })

    fireEvent.mouseDown(within(screen.getByTestId('helper-type-select')).getByRole('combobox'))
    fireEvent.click(await screen.findByRole('option', { name: 'ExpressionDerived' }))

    await user.type(screen.getByLabelText(/Name \(slug\)/i), 'too_warm')
    await user.type(screen.getByLabelText(/Display name/i), 'Too warm')
    await user.type(await screen.findByLabelText('expression body'), '1 + 1')

    const submit = screen.getAllByRole('button', { name: /^create$/i })[0]
    expect(submit).toBeDisabled()

    fireEvent.mouseDown(within(screen.getByTestId('helper-result-type-select')).getByRole('combobox'))
    fireEvent.click(await screen.findByRole('option', { name: 'Collection<Int>?' }))
    expect(submit).toBeEnabled()

    await user.click(submit)
    await waitFor(() =>
      expect(create).toHaveBeenCalledWith(
        expect.objectContaining({ type: 'ExpressionDerived', resultType: 'Collection<Int>?' }),
      ),
    )
  })

  it('shows the stored result type in the edit dialog and does not let it change', async () => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper({ resultType: 'Number?' })])

    render(<HelpersPage />)
    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    const select = await screen.findByTestId('helper-result-type-select')
    expect(within(select).getByRole('combobox')).toHaveTextContent('Number?')
    expect(within(select).getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
  })

  it('lets a helper stored without a result type declare one on edit, and sends only that', async () => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper({ resultType: null })])
    const update = vi.spyOn(apiClient.helpers, 'update').mockResolvedValue(makeExpressionHelper())

    render(<HelpersPage />)
    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))

    const select = await screen.findByTestId('helper-result-type-select')
    expect(within(select).getByRole('combobox')).not.toHaveAttribute('aria-disabled', 'true')

    fireEvent.mouseDown(within(select).getByRole('combobox'))
    fireEvent.click(await screen.findByRole('option', { name: 'Boolean' }))
    await user.click(screen.getByRole('button', { name: /^save$/i }))

    await waitFor(() =>
      expect(update).toHaveBeenCalledWith(
        '22222222-2222-4222-8222-222222222222',
        expect.objectContaining({ resultType: 'Boolean' }),
      ),
    )
  })

  it('does not send a result type when an edit leaves a typed helper alone', async () => {
    const user = setupUser()
    stubSchema()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeExpressionHelper()])
    const update = vi.spyOn(apiClient.helpers, 'update').mockResolvedValue(makeExpressionHelper())

    render(<HelpersPage />)
    const row = await screen.findByTestId('helper-row-too_warm')
    await user.click(within(row).getByRole('button', { name: /edit/i }))
    await user.click(await screen.findByRole('button', { name: /^save$/i }))

    await waitFor(() => expect(update).toHaveBeenCalled())
    expect(update.mock.calls[0][1]).not.toHaveProperty('resultType')
  })
})
