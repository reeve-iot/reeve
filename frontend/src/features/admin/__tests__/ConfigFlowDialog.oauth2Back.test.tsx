import { act, cleanup, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { ConfigFlowDialog } from '../ConfigFlowDialog'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'
import { server } from '../../../test/server'

function formStep(id: string, title: string, label: string, defaultValue: string): ConfigFlowStep {
  return {
    id,
    title,
    description: null,
    mode: 'Form',
    fields: [{ name: id, label, type: 'Text', required: false, sensitive: false, defaultValue, description: null }],
    oAuthAuthorizationUrl: null,
    pollIntervalMs: null,
    allowBack: true,
  }
}

function oauthStep(id: string, url: string, allowBack: boolean): ConfigFlowStep {
  return {
    id,
    title: `Connect ${id}`,
    description: null,
    mode: 'OAuth2',
    fields: null,
    oAuthAuthorizationUrl: url,
    pollIntervalMs: null,
    allowBack,
  }
}

const accountStep = formStep('account', 'Account details', 'Username', 'alice')
const finishStep = formStep('finish', 'Finish', 'Nickname', 'bob')
const authorizeUrl = (n: number) => `https://accounts.example.com/authorize?state=s${n}`

type Replies = Record<string, () => ConfigFlowStep>

function serveSteps(replies: Replies, submitted: string[] = []) {
  server.use(
    http.post('/api/plugins/config-flow/:flowId/submit', async ({ request }) => {
      const body = (await request.json()) as { stepId: string }
      submitted.push(body.stepId)
      return HttpResponse.json({ step: replies[body.stepId]() })
    }),
  )
  return submitted
}

function renderDialog(first: ConfigFlowStep) {
  render(
    <ConfigFlowDialog
      open
      pluginTypeId="spotify"
      pluginDisplayName="Spotify"
      onClose={vi.fn()}
      onComplete={vi.fn()}
      initialFlow={{ flowId: 'flow-1', step: first }}
    />,
  )
}

async function signIn(user: ReturnType<typeof setupUser>, stepId: string) {
  await user.click(await screen.findByRole('button', { name: /^authorize$/i }))
  act(() => {
    window.dispatchEvent(
      new MessageEvent('message', {
        data: { type: 'oauth-complete', flowId: 'flow-1', stepId },
        origin: window.location.origin,
      }),
    )
  })
}

const next = () => screen.findByRole('button', { name: /^next$/i })
const stepperLabels = () => Array.from(document.querySelectorAll('.MuiStepLabel-label')).map((el) => el.textContent ?? '')

describe('ConfigFlowDialog — Back across an OAuth2 step', () => {
  let originalOpen: typeof window.open

  beforeEach(() => {
    originalOpen = window.open
    window.open = vi.fn().mockReturnValue({ close: vi.fn(), closed: false } as unknown as Window)
  })

  afterEach(() => {
    window.open = originalOpen
    cleanup()
  })

  it('skips a sign-in step that allows Back, shows the earlier step with its defaults and issues a fresh link on Next', async () => {
    let issued = 0
    const submitted = serveSteps({
      account: () => oauthStep('connect', authorizeUrl(++issued), true),
      connect: () => finishStep,
    })

    const user = setupUser()
    renderDialog(accountStep)
    await user.click(await next())
    await signIn(user, 'connect')
    await screen.findByLabelText(/nickname/i)
    await user.click(screen.getByRole('button', { name: /^back$/i }))

    expect(await screen.findByLabelText(/username/i)).toHaveValue('alice')
    expect(screen.queryByRole('button', { name: /^authorize$/i })).toBeNull()

    await user.click(await next())
    await user.click(await screen.findByRole('button', { name: /^authorize$/i }))
    expect(window.open).toHaveBeenLastCalledWith(authorizeUrl(2), 'reeve_oauth', expect.any(String))
    expect(submitted).toEqual(['account', 'connect', 'account'])
  })

  it('offers no Back after a sign-in step that disallows Back', async () => {
    serveSteps({
      account: () => oauthStep('connect', authorizeUrl(1), false),
      connect: () => finishStep,
    })

    const user = setupUser()
    renderDialog(accountStep)
    await user.click(await next())
    await signIn(user, 'connect')

    await screen.findByLabelText(/nickname/i)
    expect(screen.queryByRole('button', { name: /^back$/i })).toBeNull()
  })

  it('skips two consecutive sign-in steps that allow Back', async () => {
    serveSteps({
      account: () => oauthStep('first', authorizeUrl(1), true),
      first: () => oauthStep('second', authorizeUrl(2), true),
      second: () => finishStep,
    })

    const user = setupUser()
    renderDialog(accountStep)
    await user.click(await next())
    await signIn(user, 'first')
    await signIn(user, 'second')
    await screen.findByLabelText(/nickname/i)
    await user.click(screen.getByRole('button', { name: /^back$/i }))

    expect(await screen.findByLabelText(/username/i)).toHaveValue('alice')
    expect(stepperLabels()).toEqual([])
  })

  it('goes back through ordinary steps one at a time without duplicating a step', async () => {
    const middle = formStep('middle', 'Middle', 'Region', 'eu')
    serveSteps({
      account: () => middle,
      middle: () => finishStep,
    })

    const user = setupUser()
    renderDialog(accountStep)
    await user.click(await next())
    await user.click(await next())
    await screen.findByLabelText(/nickname/i)
    expect(stepperLabels()).toEqual(['Account details', 'Middle', 'Finish'])

    await user.click(screen.getByRole('button', { name: /^back$/i }))
    expect(await screen.findByLabelText(/region/i)).toHaveValue('eu')
    expect(stepperLabels()).toEqual(['Account details', 'Middle'])

    await user.click(screen.getByRole('button', { name: /^back$/i }))
    expect(await screen.findByLabelText(/username/i)).toHaveValue('alice')
    await waitFor(() => expect(stepperLabels()).toEqual([]))
  })
})
