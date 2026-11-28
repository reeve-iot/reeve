import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { testIds } from '../../test/fixtures'
import { stubBrowserLocale } from '../../test/browserLocale'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'
import { WorkflowInputParametersForm } from './WorkflowInputParametersForm'

stubBrowserLocale('de-DE')

const workflowId = '0b6f7d3e-9f0c-4a55-8d5a-6f3f7c0d1e21'

function Host({ onChange }: { onChange: (json: string) => void }) {
  const guard = useDecimalGuard()
  return (
    <DecimalGuardContext value={guard.registry}>
      <WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={null} onChange={onChange} />
      <button type="button" disabled={guard.blocked}>
        Save
      </button>
    </DecimalGuardContext>
  )
}

describe('WorkflowInputParametersForm number parameter in a browser that groups with "."', () => {
  it('refuses a typed "1.500" instead of passing 1.5 on, and passes the comma reading', async () => {
    server.use(
      http.get(`/api/workflows/${workflowId}`, () =>
        HttpResponse.json({
          id: workflowId, name: 'W', description: null, hostMetadata: null, definitionJson: '{}',
          inputParametersJson: JSON.stringify([{ name: 'rate', displayName: 'Rate', type: 'number', isRequired: false }]),
          outputParametersJson: null, isEnabled: true, hasImportWarnings: false, revision: 3, importWarningsJson: null,
          createdByUserId: testIds.adminUser, createdAtUtc: '2026-03-31T18:00:00Z', updatedAtUtc: '2026-03-31T18:00:00Z',
        }),
      ),
    )
    const onChange = vi.fn()
    const user = setupUser()
    render(<Host onChange={onChange} />)
    const field = await screen.findByRole('textbox', { name: /Rate/ })

    await user.type(field, '1.500')

    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
    expect(JSON.parse(onChange.mock.calls.at(-1)![0] as string)).not.toEqual({ rate: 1.5 })

    await user.clear(field)
    await user.type(field, '1,5')
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled())
    expect(JSON.parse(onChange.mock.calls.at(-1)![0] as string)).toEqual({ rate: 1.5 })
  })
})
