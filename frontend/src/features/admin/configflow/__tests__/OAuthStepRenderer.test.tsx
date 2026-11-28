import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { OAuthStepRenderer } from '../OAuthStepRenderer'
import { theme } from '../../../../lib/theme'
import type { ConfigFlowStep } from '../../../../contracts/generated/configFlow'

const FLOW_ID = 'flow-1'

function buildOAuthStep(overrides: Partial<ConfigFlowStep> = {}): ConfigFlowStep {
  return {
    id: 'oauth-step',
    title: 'Authorise with provider',
    description: 'Click Authorize to open the OAuth popup.',
    mode: 'OAuth2',
    allowBack: false,
    oAuthAuthorizationUrl: 'https://example.com/authorize?state=abc&code_challenge=xyz',
    ...overrides,
  }
}

interface MockWindow {
  close: ReturnType<typeof vi.fn>
  closed: boolean
}

function nearMatchOrigin() {
  const base = new URL(window.location.origin)
  return `${base.protocol}//${base.hostname}:${base.port ? Number(base.port) + 1 : 81}`
}

function complete(overrides: Record<string, unknown> = {}) {
  return { type: 'oauth-complete', flowId: FLOW_ID, stepId: 'oauth-step', ...overrides }
}

function post(data: unknown, origin = window.location.origin) {
  act(() => {
    window.dispatchEvent(new MessageEvent('message', { data, origin }))
  })
}

function announce(data: unknown) {
  const channel = new BroadcastChannel('reeve-oauth')
  channel.postMessage(data)
  channel.close()
}

function failed(overrides: Record<string, unknown> = {}) {
  return { type: 'oauth-error', flowId: FLOW_ID, stepId: 'oauth-step', ...overrides }
}

function renderer(onSubmit: () => void, isPending: boolean) {
  return (
    <ThemeProvider theme={theme}>
      <OAuthStepRenderer flowId={FLOW_ID} step={buildOAuthStep()} isPending={isPending} onSubmit={onSubmit} onCancel={() => {}} />
    </ThemeProvider>
  )
}

function renderAndAuthorize(onSubmit = vi.fn()) {
  const view = render(renderer(onSubmit, false))
  fireEvent.click(screen.getByRole('button', { name: /^authorize$/i }))
  return Object.assign(onSubmit, { rerenderPending: (isPending: boolean) => view.rerender(renderer(onSubmit, isPending)) })
}

describe('OAuthStepRenderer', () => {
  let originalOpen: typeof window.open
  let popup: MockWindow

  beforeEach(() => {
    originalOpen = window.open
    popup = { close: vi.fn(), closed: false }
    window.open = vi.fn().mockReturnValue(popup as unknown as Window)
  })

  afterEach(() => {
    window.open = originalOpen
    vi.useRealTimers()
  })

  it('opens the host-derived authorization URL in a popup', () => {
    renderAndAuthorize()

    expect(window.open).toHaveBeenCalledWith(buildOAuthStep().oAuthAuthorizationUrl, 'reeve_oauth', expect.any(String))
    expect(screen.getByText(/waiting for authorization/i)).toBeVisible()
  })

  it('submits the step when the callback page reports this flow and step complete', () => {
    const onSubmit = renderAndAuthorize()

    post(complete())

    expect(onSubmit).toHaveBeenCalledTimes(1)
    expect(onSubmit).toHaveBeenCalledWith({})
  })

  it.each([
    ['another origin', complete(), 'https://evil.example.com'],
    ['a near-match origin', complete(), nearMatchOrigin()],
    ['another flow', complete({ flowId: 'flow-2' }), undefined],
    ['another step', complete({ stepId: 'other-step' }), undefined],
    ['another message type', complete({ type: 'something-else' }), undefined],
    ['an error of another flow', failed({ flowId: 'flow-2' }), undefined],
    ['an error of another step', failed({ stepId: 'other-step' }), undefined],
    ['an error naming no flow', { type: 'oauth-error' }, undefined],
    ['a provider code posted directly', { code: 'attacker-code', state: 'abc' }, undefined],
    ['a non-object message', 'oauth-complete', undefined],
  ])('ignores an announcement from %s', (_name, data, origin) => {
    const onSubmit = renderAndAuthorize()

    post(data, origin)

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByText(/waiting for authorization/i)).toBeVisible()
    expect(screen.queryByRole('alert')).toBeNull()
  })

  it('ignores another flow\'s error on the callback channel and still completes its own', async () => {
    const onSubmit = renderAndAuthorize()

    announce(failed({ flowId: 'flow-2' }))
    announce(complete())

    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1))
    expect(screen.queryByRole('alert')).toBeNull()
  })

  it('listens again when the host answers the submit without advancing the step', () => {
    const onSubmit = renderAndAuthorize()

    post(complete())
    onSubmit.rerenderPending(true)
    onSubmit.rerenderPending(false)
    post(complete())

    expect(onSubmit).toHaveBeenCalledTimes(2)
  })

  it('submits only once and keeps ignoring other origins after completing', () => {
    const onSubmit = renderAndAuthorize()

    post(complete())
    post(complete())
    post(complete(), 'https://evil.example.com')

    expect(onSubmit).toHaveBeenCalledTimes(1)
  })

  it('shows the failure the callback page reports and submits nothing', () => {
    const onSubmit = renderAndAuthorize()

    post(failed())

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByRole('alert')).toHaveTextContent(/authorization failed/i)
    expect(screen.queryByText(/waiting for authorization/i)).toBeNull()
  })

  it('submits the step when the completion arrives on the callback channel instead of the opener', async () => {
    const onSubmit = renderAndAuthorize()

    announce(complete({ flowId: 'flow-2' }))
    announce(complete())

    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1))
    expect(onSubmit).toHaveBeenCalledWith({})
  })

  it('submits once when the callback page announces on both the channel and the opener', async () => {
    const onSubmit = renderAndAuthorize()

    announce(complete())
    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1))
    post(complete())

    expect(onSubmit).toHaveBeenCalledTimes(1)
  })

  it('keeps waiting with an explicit restart when the popup reads closed', () => {
    vi.useFakeTimers()
    const onSubmit = renderAndAuthorize()

    popup.closed = true
    act(() => {
      vi.advanceTimersByTime(5000)
    })

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByText(/waiting for authorization/i)).toBeVisible()
    expect(screen.queryByRole('button', { name: /^authorize$/i })).toBeNull()

    fireEvent.click(screen.getByRole('button', { name: /restart authorization/i }))
    expect(screen.getByRole('button', { name: /^authorize$/i })).toBeEnabled()
  })

  it('still submits a completion that arrives after the popup closed', () => {
    const onSubmit = renderAndAuthorize()

    popup.closed = true
    post(complete())

    expect(onSubmit).toHaveBeenCalledTimes(1)
  })
})
