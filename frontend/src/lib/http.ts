import axios, { type AxiosError, type AxiosRequestConfig } from 'axios'
import { ZodError, type ZodType } from 'zod'
import { getApiBaseUrl } from './env'
import { capabilitySwitchNamed } from '../contracts/capabilitySwitches'
import { currentUserSchema } from '../contracts/generated/identity'
import { problemDetailsSchema } from '../contracts/primitives'
import { endSession } from '../features/auth/endSession'
import { useAuthStore } from '../features/auth/authStore'
import { queryClient } from './queryClient'
import { queryKeys } from './queryKeys'
import { ApiError, isCapabilitySwitchedOffCode, isFeatureManagedCode } from './apiErrors'

export { ApiError }

declare module 'axios' {
  interface AxiosRequestConfig {
    credentialRecheck?: boolean
  }
}

export function readRetryAfterSeconds(header: unknown, now: number = Date.now()): number | undefined {
  if (typeof header !== 'string') return undefined
  const text = header.trim()
  if (/^\d+$/.test(text)) return Number(text)
  if (!/[a-z]/i.test(text)) return undefined
  const at = Date.parse(text)
  return Number.isNaN(at) ? undefined : Math.max(0, Math.ceil((at - now) / 1000))
}

const api = axios.create({
  baseURL: getApiBaseUrl() || undefined,
  withCredentials: true,
  headers: {
    'Content-Type': 'application/json',
  },
})

function extractProblemDetailsMessage(
  data: ReturnType<typeof problemDetailsSchema.safeParse>,
  fallback: string,
): string {
  if (!data.success) return fallback

  const pd = data.data as Record<string, unknown>

  if (typeof pd.detail === 'string' && pd.detail.length > 0) {
    return pd.detail
  }

  if (pd.errors && typeof pd.errors === 'object' && !Array.isArray(pd.errors)) {
    const fieldMessages = Object.entries(pd.errors as Record<string, unknown>)
      .flatMap(([field, msgs]) => {
        const messages = Array.isArray(msgs) ? msgs : [String(msgs)]
        return messages.map((m) => `${field}: ${m}`)
      })
    if (fieldMessages.length > 0) {
      return fieldMessages.join('; ')
    }
  }

  if (typeof pd.title === 'string' && pd.title.length > 0) {
    return pd.title
  }

  return fallback
}

function readHeader(headers: unknown, name: string): string | undefined {
  const value = (headers as Record<string, unknown> | undefined)?.[name]
  return typeof value === 'string' && value.length > 0 ? value : undefined
}

let managedReloadInFlight = false

function managedRefusalIsAlreadyKnown(error: ApiError): boolean {
  const features = useAuthStore.getState().user?.features
  if (isCapabilitySwitchedOffCode(error.errorCode)) {
    const capability = capabilitySwitchNamed((error.data as { capability?: unknown } | null | undefined)?.capability)
    return capability !== undefined && features?.[capability] === false
  }
  const feature = (error.data as { feature?: unknown } | null | undefined)?.feature
  return typeof feature === 'string' && (features?.managedFeatures ?? []).includes(feature)
}

function reloadCurrentUserOnManagedRefusal(error: ApiError): void {
  if (error.status !== 409 || !(isFeatureManagedCode(error.errorCode) || isCapabilitySwitchedOffCode(error.errorCode))) return
  if (managedReloadInFlight) return
  if (managedRefusalIsAlreadyKnown(error)) return
  managedReloadInFlight = true
  api
    .request({ method: 'GET', url: '/api/auth/me' })
    .then((response) => {
      const user = currentUserSchema.parse(response.data)
      queryClient.setQueryData(queryKeys.auth.me, user)
      useAuthStore.getState().updateCurrentUser(user)
    })
    .catch(() => undefined)
    .finally(() => {
      managedReloadInFlight = false
    })
}

const DATABASE_UNAVAILABLE_CODE = 'database_unavailable'
const DATABASE_UNAVAILABLE_MESSAGE = 'The database is not answering. Try again in a moment.'

function describeUnavailable(errorCode: string | undefined, message: string): string {
  return errorCode === DATABASE_UNAVAILABLE_CODE ? DATABASE_UNAVAILABLE_MESSAGE : message
}

function toApiError(error: unknown) {
  if (error instanceof ApiError) {
    return error
  }

  if (error instanceof ZodError) {
    return new ApiError(error.issues.map((issue) => issue.message).join(', '))
  }

  const axiosError = error as AxiosError
  const parsedProblem = problemDetailsSchema.safeParse(axiosError.response?.data)
  const message = extractProblemDetailsMessage(parsedProblem, axiosError.message || 'Request failed')

  const rawErrorCode = parsedProblem.success
    ? (parsedProblem.data as { errorCode?: unknown }).errorCode
    : undefined
  const errorCode = typeof rawErrorCode === 'string' ? rawErrorCode : undefined

  const status = axiosError.response?.status
  const retryAfterSeconds = readRetryAfterSeconds(axiosError.response?.headers?.['retry-after'])
  const data = axiosError.response?.data

  return new ApiError(
    status === 503 ? describeUnavailable(errorCode, message) : message,
    status,
    errorCode,
    data,
    retryAfterSeconds,
  )
}

export function isProviderUnavailable(error: unknown): boolean {
  return error instanceof ApiError && error.status === 503
}

export function isUnauthenticated(error: unknown): boolean {
  return error instanceof ApiError && error.status === 401
}

const UNAUTHENTICATED_DETAIL = 'Unauthenticated'

function isSessionEndingUnauthorized(error: AxiosError): boolean {
  if (error.response?.status !== 401) {
    return false
  }
  if (error.config?.credentialRecheck !== true) {
    return true
  }
  const parsed = problemDetailsSchema.safeParse(error.response.data)
  const detail = parsed.success ? (parsed.data as { detail?: unknown }).detail : undefined
  return typeof detail !== 'string' || detail === UNAUTHENTICATED_DETAIL
}

async function decodeBlobProblem(error: AxiosError): Promise<void> {
  const response = error.response
  if (!response || !(response.data instanceof Blob)) return
  const contentType = readHeader(response.headers, 'content-type') ?? response.data.type
  if (!/json/i.test(contentType ?? '')) return
  try {
    response.data = JSON.parse(await response.data.text())
  } catch {
    return
  }
}

api.interceptors.response.use(
  (response) => response,
  async (error: AxiosError) => {
    await decodeBlobProblem(error)
    if (isSessionEndingUnauthorized(error)) {
      endSession()
    }
    const apiError = toApiError(error)
    reloadCurrentUserOnManagedRefusal(apiError)
    return Promise.reject(apiError)
  },
)

export { api }

export async function apiRequest<T>(
  config: AxiosRequestConfig,
  schema: ZodType<T>,
  signal?: AbortSignal,
): Promise<T> {
  return (await apiRequestWithHeader(config, schema, null, signal)).data
}

export async function apiRequestWithHeader<T>(
  config: AxiosRequestConfig,
  schema: ZodType<T>,
  header: string | null,
  signal?: AbortSignal,
): Promise<{ data: T; header: string | undefined }> {
  try {
    const response = await api.request({ ...config, signal })
    const data = response.status === 204 || response.data === '' ? undefined : response.data
    return { data: schema.parse(data), header: header === null ? undefined : readHeader(response.headers, header) }
  } catch (error) {
    if (axios.isCancel(error)) {
      throw error
    }
    throw toApiError(error)
  }
}
