import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider, createTheme } from '@mui/material/styles'
import { OAuthStepRenderer } from '../OAuthStepRenderer'
import type { ConfigFlowStep } from '../../../../contracts/generated/configFlow'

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

const oauthTestTheme = createTheme()

function renderWithTheme(ui: React.ReactElement) {
  return render(<ThemeProvider theme={oauthTestTheme}>{ui}</ThemeProvider>)
}

interface MockWindow {
  close: ReturnType<typeof vi.fn>
  closed: boolean
}

describe('OAuthStepRenderer (storage and history)', () => {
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

  it('renderer does not read or write localStorage, sessionStorage, or history', () => {
    let localStorageAccessCount = 0
    let sessionStorageAccessCount = 0
    let historyAccessCount = 0

    const originalLocalStorage = window.localStorage
    const fakeLocalStorage = new Proxy(originalLocalStorage, {
      get(target, prop, receiver) {
        if (prop !== Symbol.toPrimitive && prop !== 'toString') {
          localStorageAccessCount++
        }
        return Reflect.get(target, prop, receiver)
      },
      set(target, prop, value) {
        localStorageAccessCount++
        return Reflect.set(target, prop, value)
      },
    })
    const originalSessionStorage = window.sessionStorage
    const fakeSessionStorage = new Proxy(originalSessionStorage, {
      get(target, prop, receiver) {
        if (prop !== Symbol.toPrimitive && prop !== 'toString') {
          sessionStorageAccessCount++
        }
        return Reflect.get(target, prop, receiver)
      },
      set(target, prop, value) {
        sessionStorageAccessCount++
        return Reflect.set(target, prop, value)
      },
    })
    const originalPushState = window.history.pushState.bind(window.history)
    const originalReplaceState = window.history.replaceState.bind(window.history)
    window.history.pushState = (...args) => { historyAccessCount++; return originalPushState(...args) }
    window.history.replaceState = (...args) => { historyAccessCount++; return originalReplaceState(...args) }

    Object.defineProperty(window, 'localStorage', { value: fakeLocalStorage, configurable: true })
    Object.defineProperty(window, 'sessionStorage', { value: fakeSessionStorage, configurable: true })

    try {
      const onSubmit = vi.fn()
      const step = buildOAuthStep()

      renderWithTheme(
        <OAuthStepRenderer
          flowId="flow-1"
          step={step}
          isPending={false}
          onSubmit={onSubmit}
          onCancel={() => {}}
        />,
      )

      fireEvent.click(screen.getByRole('button', { name: /authorize/i }))
      expect(window.open).toHaveBeenCalledTimes(1)

      act(() => {
        window.dispatchEvent(
          new MessageEvent('message', {
            data: { type: 'oauth-complete', flowId: 'flow-1', stepId: 'oauth-step' },
            origin: 'https://evil.example.com',
          }),
        )
      })

      act(() => {
        window.dispatchEvent(
          new MessageEvent('message', {
            data: { type: 'oauth-complete', flowId: 'flow-1', stepId: 'oauth-step' },
            origin: window.location.origin,
          }),
        )
      })

      expect(onSubmit).toHaveBeenCalledTimes(1)

      expect(localStorageAccessCount).toBe(0)
      expect(sessionStorageAccessCount).toBe(0)
      expect(historyAccessCount).toBe(0)
    } finally {
      Object.defineProperty(window, 'localStorage', { value: originalLocalStorage, configurable: true })
      Object.defineProperty(window, 'sessionStorage', { value: originalSessionStorage, configurable: true })
      window.history.pushState = originalPushState
      window.history.replaceState = originalReplaceState
    }
  })
})
