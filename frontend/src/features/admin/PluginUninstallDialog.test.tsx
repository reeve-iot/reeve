import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { AppThemeProvider } from '../../lib/theme-provider'
import { queryKeys } from '../../lib/queryKeys'
import { server } from '../../test/server'
import { PluginUninstallDialog } from './PluginUninstallDialog'
import { render as renderShared } from '../../test/render'

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

function renderDialog(onClose: () => void = () => {}) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const result = render(
    <AppThemeProvider>
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>
          <PluginUninstallDialog
            open
            pluginTypeId="acme-agent"
            displayName="Acme Agent"
            canViewRuns
            onClose={onClose}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </AppThemeProvider>,
  )
  return { ...result, queryClient }
}

function confirmButton() {
  return screen.getByTestId('uninstall-confirm')
}

describe('PluginUninstallDialog', () => {
  it('names the instances that block the uninstall instead of showing a generic error', async () => {
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', () =>
        HttpResponse.json(
          {
            status: 409,
            title: 'Plugin type still has instances',
            detail: 'Delete its instances first.',
            reason: 'instances_exist',
            instances: ['Garage agent', 'Kitchen agent'],
          },
          { status: 409 },
        ),
      ),
    )
    renderDialog()

    await userEvent.click(confirmButton())

    const blocked = await screen.findByTestId('uninstall-blocked-by-instances')
    expect(blocked).toHaveTextContent('Garage agent')
    expect(blocked).toHaveTextContent('Kitchen agent')
    expect(screen.queryByTestId('uninstall-error')).not.toBeInTheDocument()
  })

  it('points at the page where the blocking instances are deleted', async () => {
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', () =>
        HttpResponse.json({ reason: 'instances_exist', instances: ['Kitchen agent'] }, { status: 409 }),
      ),
    )
    renderDialog()

    await userEvent.click(confirmButton())

    const link = await screen.findByRole('link', { name: /integrations/i })
    expect(link).toHaveAttribute('href', '/app/admin/plugins')
  })

  it('stays open after a refusal so the operator can read the list', async () => {
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', () =>
        HttpResponse.json({ reason: 'instances_exist', instances: ['Kitchen agent'] }, { status: 409 }),
      ),
    )
    const onClose = vi.fn()
    renderDialog(onClose)

    await userEvent.click(confirmButton())

    await screen.findByTestId('uninstall-blocked-by-instances')
    expect(onClose).not.toHaveBeenCalled()
    expect(confirmButton()).toBeEnabled()
  })

  it('reports a refused permission as a permission problem, not as an instance list', async () => {
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', () =>
        HttpResponse.json(
          { status: 403, title: 'Forbidden', detail: 'Missing permission: integrations.manage' },
          { status: 403 },
        ),
      ),
    )
    renderDialog()

    await userEvent.click(confirmButton())

    expect(await screen.findByTestId('uninstall-error')).toHaveTextContent(
      /requires the integrations\.manage permission/i,
    )
    expect(screen.queryByTestId('uninstall-blocked-by-instances')).not.toBeInTheDocument()
  })

  it('reports a successful uninstall and closes', async () => {
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', () => new HttpResponse(null, { status: 204 })),
    )
    const onClose = vi.fn()
    renderDialog(onClose)

    await userEvent.click(confirmButton())

    await waitFor(() => expect(onClose).toHaveBeenCalled())
  })

  it('refreshes the installed types and the instance list once the type is gone', async () => {
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', () => new HttpResponse(null, { status: 204 })),
    )
    const { queryClient } = renderDialog()
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries')

    await userEvent.click(confirmButton())

    await waitFor(() =>
      expect(invalidate).toHaveBeenCalledWith({ queryKey: queryKeys.pluginTypes }),
    )
    expect(invalidate).toHaveBeenCalledWith({ queryKey: queryKeys.pluginInstances })
  })

  it('sends one DELETE however many times the confirm is clicked while it is in flight', async () => {
    let deletes = 0
    let release: () => void = () => {}
    const inFlight = new Promise<void>((resolve) => {
      release = resolve
    })
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', async () => {
        deletes += 1
        await inFlight
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser({ pointerEventsCheck: 0 })
    renderDialog()

    await user.click(confirmButton())
    await waitFor(() => expect(deletes).toBe(1))
    await user.click(confirmButton())
    await user.click(confirmButton())
    release()

    expect(deletes).toBe(1)
  })

  describe('the uninstall answer', () => {
    const RUN_ID = 'e1e1e1e1-e1e1-4e1e-8e1e-e1e1e1e1e1e1'

    function answerWith(body: Record<string, unknown>) {
      server.use(http.delete('/api/plugins/types/:pluginTypeId', () => HttpResponse.json(body)))
    }

    function renderAnswerDialog(onClose: () => void = () => {}, canViewRuns = true) {
      renderShared(
        <PluginUninstallDialog open pluginTypeId="acme-agent" displayName="Acme Agent" canViewRuns={canViewRuns} onClose={onClose} />,
      )
    }

    it('names the runs that kept the blocks, links to each and to the affected-runs list, and says starts stay refused', async () => {
      answerWith({
        blocks: 'kept',
        runs: [{ executionId: RUN_ID, workflowId: 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1', workflowName: 'Morning', status: 'Suspended' }],
      })
      const onClose = vi.fn()
      renderAnswerDialog(onClose)

      await userEvent.click(confirmButton())

      const answer = await screen.findByTestId('uninstall-answer')
      expect(answer).toHaveTextContent(/stay until the restart/i)
      expect(answer).toHaveTextContent(/one live run still uses them/i)
      expect(answer).toHaveTextContent(/new starts of workflows that use them are refused until the restart/i)
      expect(screen.getByRole('link', { name: 'Morning' })).toHaveAttribute('href', `/app/admin/workflows/executions/${RUN_ID}`)
      const all = screen.getByRole('link', { name: /every live run that uses this plugin/i }).getAttribute('href') ?? ''
      expect(new URLSearchParams(all.split('?')[1]).get('pluginTypeId')).toBe('acme-agent')
      expect(onClose).not.toHaveBeenCalled()

      await userEvent.click(screen.getByTestId('uninstall-done'))
      expect(onClose).toHaveBeenCalled()
    })

    it('names the runs without links for an operator who cannot view runs', async () => {
      answerWith({
        blocks: 'kept',
        runs: [{ executionId: RUN_ID, workflowId: 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1', workflowName: 'Morning', status: 'Suspended' }],
      })
      renderAnswerDialog(() => {}, false)

      await userEvent.click(confirmButton())

      const answer = await screen.findByTestId('uninstall-answer')
      expect(answer).toHaveTextContent('Morning')
      expect(screen.queryByRole('link', { name: 'Morning' })).not.toBeInTheDocument()
      expect(screen.queryByRole('link', { name: /every live run that uses this plugin/i })).not.toBeInTheDocument()
    })

    it('says why the runs could not be counted when the wait could not read them', async () => {
      answerWith({ blocks: 'kept', runs: [], reason: 'the live runs could not be read: timeout' })
      renderAnswerDialog()

      await userEvent.click(confirmButton())

      expect(await screen.findByTestId('uninstall-answer')).toHaveTextContent(/whether a live run still uses them is unknown: the live runs could not be read: timeout\./i)
    })

    it.each([
      ['removed', /blocks were removed: no live run used them/i],
      ['none', /no native workflow blocks/i],
      ['ended', /ended before it settled: the type was installed again/i],
    ])('reports a %s answer and waits for the operator to close it', async (blocks, text) => {
      answerWith({ blocks, runs: [], reason: blocks === 'ended' ? 'the type was installed again' : null })
      const onClose = vi.fn()
      renderAnswerDialog(onClose)

      await userEvent.click(confirmButton())

      expect(await screen.findByTestId('uninstall-answer')).toHaveTextContent(text)
      expect(onClose).not.toHaveBeenCalled()
    })
  })
})
