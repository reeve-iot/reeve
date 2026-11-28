import { waitFor } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { z } from 'zod'
import { server } from '../test/server'
import { ApiError, apiRequest } from './http'
import { useAuthStore } from '../features/auth/authStore'
import { featureKeys } from '../contracts/featureKeys'
import { buildUser } from '../test/fixtures'

const URL = '/api/feature-managed-test'
const okSchema = z.object({ ok: z.boolean() })

function managedProblem() {
  return HttpResponse.json(
    { title: 'Conflict', status: 409, detail: 'managed', errorCode: 'feature_managed', feature: featureKeys.egress },
    { status: 409 },
  )
}

function serveMe() {
  const calls = { count: 0 }
  server.use(
    http.get('/api/auth/me', () => {
      calls.count += 1
      return HttpResponse.json(
        buildUser(['egress.view', 'egress.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.egress] }),
      )
    }),
  )
  return calls
}

describe('http.ts — a write refused because the feature is managed', () => {
  it('reloads me so the user flags list the feature, and still fails the write', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['egress.view', 'egress.manage']) })
    const me = serveMe()
    server.use(http.post(URL, managedProblem))

    const error = await apiRequest({ url: URL, method: 'POST' }, okSchema).catch((thrown: unknown) => thrown)

    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).errorCode).toBe('feature_managed')
    await waitFor(() => expect(useAuthStore.getState().user?.features?.managedFeatures).toEqual([featureKeys.egress]))
    expect(me.count).toBe(1)
  })

  it('reloads me once when several writes are refused together', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['egress.view', 'egress.manage']) })
    const me = serveMe()
    server.use(http.post(URL, managedProblem))

    await Promise.all([
      apiRequest({ url: URL, method: 'POST' }, okSchema).catch(() => undefined),
      apiRequest({ url: URL, method: 'POST' }, okSchema).catch(() => undefined),
    ])

    await waitFor(() => expect(useAuthStore.getState().user?.features?.managedFeatures).toEqual([featureKeys.egress]))
    expect(me.count).toBe(1)
  })

  it('does not reload again once the feature is already listed as managed', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['egress.view'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.egress] }),
    })
    const me = serveMe()
    server.use(http.post(URL, managedProblem))

    await apiRequest({ url: URL, method: 'POST' }, okSchema).catch(() => undefined)
    await apiRequest({ url: URL, method: 'POST' }, okSchema).catch(() => undefined)

    expect(me.count).toBe(0)
  })

  it('does not reload on a 409 with another code', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['egress.view']) })
    const me = serveMe()
    server.use(
      http.post(URL, () => HttpResponse.json({ title: 'Conflict', status: 409, errorCode: 'other' }, { status: 409 })),
    )

    await apiRequest({ url: URL, method: 'POST' }, okSchema).catch(() => undefined)

    expect(me.count).toBe(0)
    expect(useAuthStore.getState().user?.features?.managedFeatures ?? []).toEqual([])
  })

  it('reloads me when a write is refused because the deployment turned a capability off', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['workflows.manage']) })
    const calls = { count: 0 }
    server.use(
      http.get('/api/auth/me', () => {
        calls.count += 1
        return HttpResponse.json(buildUser(['workflows.manage'], ['Administrator'], { matterBridge: true, cSharpScripting: false }))
      }),
      http.post(URL, () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, errorCode: 'capability_switched_off', capability: 'csharp-scripting' },
          { status: 409 },
        ),
      ),
    )

    await apiRequest({ url: URL, method: 'POST' }, okSchema).catch(() => undefined)

    await waitFor(() => expect(useAuthStore.getState().user?.features?.cSharpScripting).toBe(false))
    expect(calls.count).toBe(1)
  })

  it('does not reload again once the switch the refusal names is already off in the user flags', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['workflows.manage'], ['Administrator'], { matterBridge: true, cSharpScripting: false }),
    })
    const calls = { count: 0 }
    server.use(
      http.get('/api/auth/me', () => {
        calls.count += 1
        return HttpResponse.json(buildUser(['workflows.manage']))
      }),
      http.post(URL, () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, errorCode: 'capability_switched_off', capability: 'csharp-scripting', setting: 'Managed:Capabilities:CSharpScripting' },
          { status: 409 },
        ),
      ),
    )

    await apiRequest({ url: URL, method: 'POST' }, okSchema).catch(() => undefined)

    expect(calls.count).toBe(0)
  })
})
