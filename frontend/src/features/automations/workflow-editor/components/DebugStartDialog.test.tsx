import { describe, it, expect, vi } from 'vitest'
import { useState } from 'react'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { testIds } from '../../../../test/fixtures'
import { DebugStartDialog } from './DebugStartDialog'

const workflowId = '0b6f7d3e-9f0c-4a55-8d5a-6f3f7c0d1e21'

function serveWorkflowWithRequiredParameter() {
  server.use(
    http.get(`/api/workflows/${workflowId}`, () =>
      HttpResponse.json({
        id: workflowId,
        name: 'Dim on demand',
        description: null,
        hostMetadata: null,
        definitionJson: '{}',
        inputParametersJson: JSON.stringify([
          { name: 'label', displayName: 'Label', type: 'string', isRequired: true },
        ]),
        outputParametersJson: null,
        isEnabled: true,
        hasImportWarnings: false,
        revision: 3,
        importWarningsJson: null,
        createdByUserId: testIds.adminUser,
        createdAtUtc: '2026-03-31T18:00:00Z',
        updatedAtUtc: '2026-03-31T18:00:00Z',
      }),
    ),
  )
}

describe('DebugStartDialog', () => {
  it('starts with the values typed into the workflow\'s own input form', async () => {
    serveWorkflowWithRequiredParameter()
    const onStart = vi.fn()
    const user = setupUser()
    render(<DebugStartDialog open workflowId={workflowId} onStart={onStart} onCancel={vi.fn()} />)

    await user.type(await screen.findByRole('textbox', { name: /Label/ }), 'porch')
    await user.click(screen.getByTestId('debug-start-confirm'))

    expect(JSON.parse(onStart.mock.calls[0][0] as string)).toEqual({ label: 'porch' })
  })

  it('leaves a required parameter empty to the server to refuse', async () => {
    serveWorkflowWithRequiredParameter()
    const onStart = vi.fn()
    const user = setupUser()
    render(<DebugStartDialog open workflowId={workflowId} onStart={onStart} onCancel={vi.fn()} />)

    await screen.findByRole('textbox', { name: /Label/ })
    await waitFor(() => expect(screen.getByTestId('debug-start-confirm')).toBeEnabled())
    await user.click(screen.getByTestId('debug-start-confirm'))

    expect(onStart).toHaveBeenCalledWith('{}')
  })

  it('keeps Start off until the workflow\'s parameters have loaded', async () => {
    server.use(http.get(`/api/workflows/${workflowId}`, () => new Promise<Response>(() => undefined)))
    render(<DebugStartDialog open workflowId={workflowId} onStart={vi.fn()} onCancel={vi.fn()} />)

    await waitFor(() => expect(screen.getByTestId('debug-start-confirm')).toBeDisabled())
  })

  it('offers the values entered before when it is opened again', async () => {
    serveWorkflowWithRequiredParameter()
    const user = setupUser()
    function Harness() {
      const [open, setOpen] = useState(true)
      return (
        <>
          <button onClick={() => setOpen((o) => !o)}>toggle</button>
          <DebugStartDialog open={open} workflowId={workflowId} onStart={vi.fn()} onCancel={vi.fn()} />
        </>
      )
    }
    render(<Harness />)
    await user.type(await screen.findByRole('textbox', { name: /Label/ }), 'porch')

    await user.click(screen.getByText('toggle', { selector: 'button' }), { pointerEventsCheck: 0 })
    await waitFor(() => expect(screen.queryByRole('textbox', { name: /Label/ })).not.toBeInTheDocument())
    await user.click(screen.getByText('toggle', { selector: 'button' }), { pointerEventsCheck: 0 })

    await waitFor(() => expect(screen.getByRole('textbox', { name: /Label/ })).toHaveValue('porch'))
  })

  describe('an optional Boolean parameter', () => {
    function serveOptionalBoolean() {
      server.use(
        http.get(`/api/workflows/${workflowId}`, () =>
          HttpResponse.json({
            id: workflowId, name: 'W', description: null, hostMetadata: null, definitionJson: '{}',
            inputParametersJson: JSON.stringify([{ name: 'armed', displayName: 'Armed', type: 'boolean', isRequired: false }]),
            outputParametersJson: null, isEnabled: true, hasImportWarnings: false, revision: 3, importWarningsJson: null,
            createdByUserId: testIds.adminUser, createdAtUtc: '2026-03-31T18:00:00Z', updatedAtUtc: '2026-03-31T18:00:00Z',
          }),
        ),
      )
    }

    it('is left out of the start when untouched, so the run takes the workflow\'s own fallback', async () => {
      serveOptionalBoolean()
      const onStart = vi.fn()
      const user = setupUser()
      render(<DebugStartDialog open workflowId={workflowId} onStart={onStart} onCancel={vi.fn()} />)

      await screen.findByRole('combobox', { name: /Armed/ })
      await waitFor(() => expect(screen.getByTestId('debug-start-confirm')).toBeEnabled())
      await user.click(screen.getByTestId('debug-start-confirm'))

      expect(onStart).toHaveBeenCalledWith('{}')
    })

    it('is sent as false when set to off', async () => {
      serveOptionalBoolean()
      const onStart = vi.fn()
      const user = setupUser()
      render(<DebugStartDialog open workflowId={workflowId} onStart={onStart} onCancel={vi.fn()} />)

      await user.click(await screen.findByRole('combobox', { name: /Armed/ }))
      await user.click(await screen.findByRole('option', { name: 'Off' }))
      await user.click(screen.getByTestId('debug-start-confirm'))

      expect(JSON.parse(onStart.mock.calls[0][0] as string)).toEqual({ armed: false })
    })
  })
})
