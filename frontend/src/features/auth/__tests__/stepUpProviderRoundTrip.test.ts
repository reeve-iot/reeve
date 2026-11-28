import { afterEach, describe, expect, it, vi } from 'vitest'
import { createElement, StrictMode } from 'react'
import { MemoryRouter } from 'react-router-dom'
import type { ReactNode } from 'react'
import { act, renderHook, waitFor } from '@testing-library/react'
import {
  clearProviderRoundTrip,
  rememberProviderHandoff,
  rememberProviderProof,
  takeProviderHandoff,
  takeProviderProof,
} from '../stepUpProviderRoundTrip'
import type { StepUpPurpose } from '../StepUpDialog'
import { useReturnedStepUpProof } from '../useReturnedStepUpProof'

const purposes: StepUpPurpose[] = [
  'disable_2fa', 'revoke_credential', 'regenerate_backup_codes', 'add_factor', 'create_password', 'reveal_secret',
]

const route = '/settings/security?tab=factors'
const routerWrapper = ({ children }: { children: ReactNode }) =>
  createElement(MemoryRouter, { initialEntries: [route] }, children)

afterEach(() => {
  clearProviderRoundTrip()
  vi.useRealTimers()
})

describe('provider step-up return handoff', () => {
  it.each(purposes)('keeps the %s purpose and safe context through a single-use return', (purpose) => {
    const returnTo = '/settings/security'
    const resumeContext = { credentialId: 'credential-1' }
    rememberProviderHandoff({ state: 'state', bindingVerifier: 'verifier', purpose, returnTo, resumeContext })

    const handoff = takeProviderHandoff('state')
    expect(handoff).toMatchObject({ purpose, returnTo, resumeContext })
    expect(takeProviderHandoff('state')).toBeNull()

    rememberProviderProof({ purpose, token: 'one-use-token', expiresAt: '2099-01-01T00:00:00.000Z', returnTo, resumeContext })
    expect(takeProviderProof(purpose, returnTo)).toMatchObject({
      kind: 'proof', proof: { purpose, token: 'one-use-token', resumeContext },
    })
    expect(takeProviderProof(purpose, returnTo)).toEqual({ kind: 'missing' })
  })

  it('keeps a matching late handoff on the step-up error path beyond both server windows', () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    rememberProviderHandoff({ state: 'late-state', bindingVerifier: 'verifier', purpose: 'reveal_secret', returnTo: '/secrets' })
    vi.setSystemTime(new Date('2026-10-07T12:16:00Z'))

    expect(takeProviderHandoff('late-state')).toMatchObject({ state: 'late-state', purpose: 'reveal_secret', expired: true })
    expect(takeProviderHandoff('late-state')).toBeNull()
  })

  it('discards a proof for another purpose or route', () => {
    rememberProviderProof({
      purpose: 'revoke_credential', token: 'one-use-token', expiresAt: '2099-01-01T00:00:00.000Z',
      returnTo: '/settings/security',
    })
    expect(takeProviderProof('disable_2fa', '/settings/security')).toEqual({ kind: 'mismatch' })
    expect(takeProviderProof('revoke_credential', '/settings/security')).toEqual({ kind: 'missing' })
  })

  it('keeps the selected secrets tab bound to the proof', () => {
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'stored-tab-proof', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: '/app/admin/integrations/secrets?tab=stored',
    })
    expect(takeProviderProof('reveal_secret', '/app/admin/integrations/secrets?tab=providers')).toEqual({ kind: 'mismatch' })
  })

  it.each([
    ['clock ten minutes ahead', '2026-10-07T12:10:00Z', '2026-10-07T12:05:00Z'],
    ['clock ten minutes behind', '2026-10-07T11:50:00Z', '2026-10-07T12:05:00Z'],
  ])('accepts a fresh proof with a %s', (_label, clientNow, serverExpiry) => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date(clientNow))
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'one-use-token', expiresAt: serverExpiry,
      returnTo: '/app/admin/integrations/secrets?tab=stored',
    })
    expect(takeProviderProof('reveal_secret', '/app/admin/integrations/secrets?tab=stored').kind).toBe('proof')
  })

  it('refuses a proof whose relative age reaches the server lifetime', () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'one-use-token', expiresAt: '2026-10-07T12:05:00Z',
      returnTo: '/app/admin/integrations/secrets?tab=stored',
    })
    vi.setSystemTime(new Date('2026-10-07T12:05:00Z'))
    expect(takeProviderProof('reveal_secret', '/app/admin/integrations/secrets?tab=stored')).toEqual({ kind: 'expired' })
  })

  it('consumes the proof only once when React Strict Mode replays mount effects', async () => {
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'strict-mode-proof', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: route,
    })
    const wrapper = ({ children }: { children: ReactNode }) =>
      createElement(StrictMode, null, routerWrapper({ children }))
    const { result } = renderHook(() => useReturnedStepUpProof('reveal_secret'), { wrapper })
    await waitFor(() => expect(result.current.kind).toBe('proof'))
    expect(result.current).toMatchObject({ kind: 'proof', proof: { token: 'strict-mode-proof' } })
    expect(takeProviderProof('reveal_secret', route)).toEqual({ kind: 'missing' })
  })

  it('expires a returned proof banner after its relative lifetime', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] })
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'short-lived-proof', expiresAt: '2026-10-07T12:05:00Z',
      returnTo: route,
    })
    const { result } = renderHook(() => useReturnedStepUpProof('reveal_secret'), { wrapper: routerWrapper })

    await act(async () => { await Promise.resolve() })
    expect(result.current.kind).toBe('proof')
    await act(async () => { vi.advanceTimersByTime(5 * 60 * 1000) })
    expect(result.current.kind).toBe('expired')
  })

  it('keeps a consumed returned proof from showing an expired banner', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] })
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'short-lived-proof', expiresAt: '2026-10-07T12:05:00Z',
      returnTo: route,
    })
    const { result, rerender } = renderHook(({ used }: { used: boolean }) => useReturnedStepUpProof('reveal_secret', used), {
      initialProps: { used: false }, wrapper: routerWrapper,
    })

    await act(async () => { await Promise.resolve() })
    expect(result.current.kind).toBe('proof')
    rerender({ used: true })
    await act(async () => { vi.advanceTimersByTime(5 * 60 * 1000) })
    expect(result.current.kind).toBe('proof')
  })

})
