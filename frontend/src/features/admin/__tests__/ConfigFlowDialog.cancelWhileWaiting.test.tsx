import { useState } from 'react'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { ConfigFlowDialog } from '../ConfigFlowDialog'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'

const formStep: ConfigFlowStep = {
  id: 'device',
  title: 'Device',
  description: null,
  mode: 'Form',
  fields: [
    { name: 'host', label: 'Address', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
  ],
  oAuthAuthorizationUrl: null,
  pollIntervalMs: null,
  allowBack: false,
}

const infoStep: ConfigFlowStep = { ...formStep, id: 'ready', title: 'Ready', mode: 'InfoMessage', fields: null }
const pollingStep: ConfigFlowStep = { ...infoStep, id: 'screen', title: 'Accept', mode: 'Polling', pollIntervalMs: 1 }
const validateStep: ConfigFlowStep = { ...infoStep, id: 'check', title: 'Check', mode: 'Validate' }

function SetupPage({ firstStep }: { firstStep: ConfigFlowStep }) {
  const [open, setOpen] = useState(true)
  const [setups, setSetups] = useState(1)
  return (
    <>
      <button
        onClick={() => {
          setSetups(setups + 1)
          setOpen(true)
        }}
      >
        Set up
      </button>
      <ConfigFlowDialog
        open={open}
        pluginTypeId="tv"
        pluginDisplayName="TV"
        onClose={() => setOpen(false)}
        onComplete={vi.fn()}
        initialFlow={{ flowId: `flow-${setups}`, step: setups === 1 ? firstStep : formStep }}
      />
    </>
  )
}

function renderSetup(firstStep: ConfigFlowStep) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>
          <SetupPage firstStep={firstStep} />
        </MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

function holdFirstSubmit() {
  let release = () => {}
  const released = new Promise<void>((resolve) => {
    release = resolve
  })
  const submitted: string[] = []
  const answered: string[] = []
  const aborted: string[] = []
  server.use(
    http.post('/api/plugins/config-flow/:flowId/submit', async ({ params }) => {
      const flowId = String(params.flowId)
      submitted.push(flowId)
      if (flowId === 'flow-1') await released
      answered.push(flowId)
      return flowId === 'flow-1'
        ? HttpResponse.json({ status: 410, detail: 'gone', errorCode: 'CONFIG_FLOW_EXPIRED' }, { status: 410 })
        : HttpResponse.json({ step: { ...infoStep, title: 'Second setup goes on' } })
    }),
    http.post('/api/plugins/config-flow/:flowId/abort', ({ params }) => {
      aborted.push(String(params.flowId))
      return new HttpResponse(null, { status: 204 })
    }),
  )
  return { release, submitted, answered, aborted }
}

afterEach(() => cleanup())

describe('ConfigFlowDialog — cancelling while the plugin works on a step', () => {
  it.each([
    ['form', formStep, /^next$/i],
    ['information', infoStep, /^continue$/i],
    ['polling', pollingStep, null],
    ['validate', validateStep, null],
  ])('closes a %s step at once and ends the setup', async (_, step, submitButton) => {
    const plugin = holdFirstSubmit()
    const user = setupUser()
    renderSetup(step)
    if (submitButton) await user.click(await screen.findByRole('button', { name: submitButton }))
    await waitFor(() => expect(plugin.submitted).toEqual(['flow-1']))

    await user.click(screen.getByRole('button', { name: /^cancel$/i }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    await waitFor(() => expect(plugin.aborted).toEqual(['flow-1']))
    plugin.release()
  })

  it('starts the next setup afresh, whatever the cancelled one still answers', async () => {
    const plugin = holdFirstSubmit()
    const user = setupUser()
    renderSetup(pollingStep)
    await waitFor(() => expect(plugin.submitted).toEqual(['flow-1']))
    await user.click(screen.getByRole('button', { name: /^cancel$/i }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: /^set up$/i }))
    const next = await screen.findByRole('button', { name: /^next$/i })
    expect(next).toBeEnabled()
    plugin.release()
    await waitFor(() => expect(plugin.answered).toEqual(['flow-1']))
    await user.click(next)

    expect((await screen.findAllByText('Second setup goes on')).length).toBeGreaterThan(0)
    expect(plugin.submitted).toEqual(['flow-1', 'flow-2'])
  })
})
