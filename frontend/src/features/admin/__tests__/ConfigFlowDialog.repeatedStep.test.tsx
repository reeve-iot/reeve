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

function makeQueryClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function Wrapper({ children, queryClient: qc }: { children: React.ReactNode; queryClient: QueryClient }) {
  return (
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{children}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

const introStep: ConfigFlowStep = {
  id: 'intro',
  title: 'What this does',
  description: 'The device downloads the firmware and verifies it itself.',
  mode: 'InfoMessage',
  fields: null,
  oAuthAuthorizationUrl: null,
  pollIntervalMs: null,
  allowBack: false,
}

const pickStep: ConfigFlowStep = {
  id: 'pick',
  title: 'Select the device',
  description: null,
  mode: 'Form',
  fields: [
    {
      name: 'nodeId',
      label: 'Node ID',
      type: 'Text',
      required: false,
      sensitive: false,
      defaultValue: null,
      description: null,
    },
  ],
  oAuthAuthorizationUrl: null,
  pollIntervalMs: null,
  allowBack: true,
}

const confirmStep: ConfigFlowStep = { ...pickStep, id: 'confirm', title: 'Confirm the version' }

function runStep(description: string): ConfigFlowStep {
  return {
    id: 'run',
    title: 'Updating the device',
    description,
    mode: 'Polling',
    fields: null,
    oAuthAuthorizationUrl: null,
    pollIntervalMs: 20,
    allowBack: false,
  }
}

function stepperLabels() {
  return Array.from(document.querySelectorAll('.MuiStepLabel-label')).map((el) => el.textContent ?? '')
}

function renderDialog() {
  render(
    <Wrapper queryClient={makeQueryClient()}>
      <ConfigFlowDialog
        open={true}
        pluginTypeId="matter"
        pluginDisplayName="Matter — ota-update"
        onClose={vi.fn()}
        onComplete={vi.fn()}
        initialFlow={{ flowId: 'flow-1', step: introStep }}
      />
    </Wrapper>,
  )
}

async function reachPickStep(user: ReturnType<typeof setupUser>) {
  renderDialog()
  await user.click(await screen.findByRole('button', { name: /^continue$/i }))
  await screen.findByLabelText(/Node ID/i)
}

afterEach(() => cleanup())

describe('ConfigFlowDialog — a step the flow re-emits', () => {
  it('refreshes a polling step in place instead of adding a stepper node per tick', async () => {
    let ticks = 0
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', async ({ request }) => {
        const body = (await request.json()) as { stepId: string }
        if (body.stepId === 'intro') return HttpResponse.json({ step: pickStep })
        ticks += 1
        return HttpResponse.json({ step: runStep(`${ticks * 1024} of 8192 bytes`) })
      }),
    )

    const user = setupUser()
    await reachPickStep(user)
    await user.click(screen.getByRole('button', { name: /^next$/i }))

    await screen.findByText('1024 of 8192 bytes')
    expect(stepperLabels()).toEqual(['What this does', 'Select the device', 'Updating the device'])

    await waitFor(() => expect(screen.getByText('4096 of 8192 bytes')).toBeInTheDocument())
    expect(stepperLabels()).toEqual(['What this does', 'Select the device', 'Updating the device'])
  })

  it('rewinds to a step the flow returns to rather than listing it twice', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', async ({ request }) => {
        const body = (await request.json()) as { stepId: string }
        if (body.stepId === 'intro') return HttpResponse.json({ step: pickStep })
        return HttpResponse.json({
          step: body.stepId === 'pick'
            ? confirmStep
            : { ...pickStep, description: 'That node id is not a number.' },
        })
      }),
    )

    const user = setupUser()
    await reachPickStep(user)
    await user.click(screen.getByRole('button', { name: /^next$/i }))
    await waitFor(() => expect(stepperLabels()).toContain('Confirm the version'))

    await user.click(screen.getByRole('button', { name: /^next$/i }))

    await screen.findByText('That node id is not a number.')
    expect(stepperLabels()).toEqual(['What this does', 'Select the device'])
  })
})
