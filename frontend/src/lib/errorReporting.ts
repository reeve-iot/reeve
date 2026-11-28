import { isRouteErrorResponse } from 'react-router-dom'
import { clientConfigResponseSchema, type FrontendErrorReporting } from '../contracts/generated/identity'
import { apiRequest } from './http'

type Sdk = typeof import('@sentry/react')

export interface ReportContext {
  componentStack?: string | null
  route?: string
}

const MAX_PENDING = 20

let state: 'idle' | 'starting' | 'on' | 'off' = 'idle'
let sdk: Sdk | null = null
let pending: { error: unknown; context: ReportContext }[] = []

export async function startErrorReporting(): Promise<void> {
  if (state !== 'idle') return
  state = 'starting'
  const settings = await readSettings()
  const loaded = settings ? await loadSdk() : null
  if (!settings || !loaded) {
    state = 'off'
    pending = []
    return
  }

  loaded.init({
    dsn: settings.dsn,
    tunnel: settings.tunnel ?? undefined,
    environment: settings.environment,
    release: settings.release,
    dataCollection: { userInfo: false, cookies: false, httpHeaders: false, httpBodies: [], urlQueryParams: false },
    tracePropagationTargets: [],
    integrations: (defaults) => defaults.filter((integration) => integration.name !== 'BrowserSession'),
  })
  sdk = loaded
  state = 'on'
  for (const report of pending) send(report.error, report.context)
  pending = []
}

export function reportError(error: unknown, context: ReportContext = {}): void {
  if (state === 'on') send(error, context)
  else if (state !== 'off' && pending.length < MAX_PENDING) pending.push({ error, context })
}

export function reportRouteError(error: unknown, info: { pattern: string; errorInfo?: { componentStack?: string | null } }) {
  if (isRouteErrorResponse(error)) return
  reportError(error, { route: info.pattern, componentStack: info.errorInfo?.componentStack })
}

export async function resetErrorReportingForTests(): Promise<void> {
  await sdk?.getClient()?.close(2000)
  sdk?.getCurrentScope().setClient(undefined)
  sdk = null
  state = 'idle'
  pending = []
}

async function readSettings(): Promise<FrontendErrorReporting | null> {
  try {
    const config = await apiRequest({ method: 'GET', url: '/api/client-config' }, clientConfigResponseSchema)
    return config.errorReporting ?? null
  } catch (error) {
    console.warn('[error-reporting] Client configuration unavailable; reporting stays off.', error)
    return null
  }
}

async function loadSdk(): Promise<Sdk | null> {
  try {
    return await import('@sentry/react')
  } catch (error) {
    console.warn('[error-reporting] SDK failed to load; reporting stays off.', error)
    return null
  }
}

function send(error: unknown, context: ReportContext) {
  const loaded = sdk!
  loaded.withScope((scope) => {
    if (context.route) scope.setTag('route', context.route)
    if (context.componentStack) loaded.captureReactException(error, { componentStack: context.componentStack })
    else loaded.captureException(error)
  })
}
