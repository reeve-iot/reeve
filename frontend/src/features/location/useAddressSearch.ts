import { useEffect, useState } from 'react'
import { z } from 'zod'

export interface GeocodeResult {
  displayName: string
  latitude: number
  longitude: number
}

const MIN_QUERY_LENGTH = 3
const DEBOUNCE_MS = 500
const RESULT_LIMIT = 5
const NOMINATIM_ENDPOINT = 'https://nominatim.openstreetmap.org/search'

const nominatimRowSchema = z.object({
  lat: z.string(),
  lon: z.string(),
  display_name: z.string(),
})
const nominatimResponseSchema = z.array(nominatimRowSchema)

export interface UseAddressSearchResult {
  results: GeocodeResult[]
  isLoading: boolean
  error: boolean
}

interface SettledSearch {
  query: string
  results: GeocodeResult[]
  error: boolean
}

const NOTHING_SETTLED: SettledSearch = { query: '', results: [], error: false }

function buildSearchUrl(query: string): string {
  const params = new URLSearchParams({
    format: 'jsonv2',
    limit: String(RESULT_LIMIT),
    addressdetails: '0',
    q: query,
  })
  return `${NOMINATIM_ENDPOINT}?${params.toString()}`
}

async function searchAddress(query: string, signal: AbortSignal): Promise<GeocodeResult[]> {
  const response = await fetch(buildSearchUrl(query), {
    signal,
    headers: { Accept: 'application/json' },
  })
  if (!response.ok) {
    throw new Error(`Nominatim search failed: ${response.status}`)
  }
  const rows = nominatimResponseSchema.parse(await response.json())
  return rows
    .map((row) => ({
      displayName: row.display_name,
      latitude: Number.parseFloat(row.lat),
      longitude: Number.parseFloat(row.lon),
    }))
    .filter((row) => Number.isFinite(row.latitude) && Number.isFinite(row.longitude))
}

export function useAddressSearch(query: string): UseAddressSearchResult {
  const [debounced, setDebounced] = useState('')
  const [settled, setSettled] = useState<SettledSearch>(NOTHING_SETTLED)

  useEffect(() => {
    const timeout = window.setTimeout(() => setDebounced(query), DEBOUNCE_MS)
    return () => window.clearTimeout(timeout)
  }, [query])

  useEffect(() => {
    const trimmed = debounced.trim()
    if (trimmed.length < MIN_QUERY_LENGTH) {
      return
    }

    const controller = new AbortController()
    searchAddress(trimmed, controller.signal)
      .then((results) => setSettled({ query: trimmed, results, error: false }))
      .catch((cause: unknown) => {
        if (controller.signal.aborted || (cause instanceof Error && cause.name === 'AbortError')) {
          return
        }
        setSettled({ query: trimmed, results: [], error: true })
      })

    return () => controller.abort()
  }, [debounced])

  const trimmed = debounced.trim()
  const enabled = trimmed.length >= MIN_QUERY_LENGTH
  const settledForCurrent = enabled && settled.query === trimmed

  return {
    results: settledForCurrent ? settled.results : [],
    isLoading: enabled && !settledForCurrent,
    error: settledForCurrent && settled.error,
  }
}
