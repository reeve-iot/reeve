import { act, renderHook } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { useAddressSearch } from './useAddressSearch'

function stubFetch(impl: () => Promise<unknown>) {
  const fetchMock = vi.fn(impl)
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

function okJson(rows: unknown) {
  return () => Promise.resolve({ ok: true, json: async () => rows } as unknown as Response)
}

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('useAddressSearch', () => {
  it('does not query before the debounce elapses, then fires exactly once', async () => {
    vi.useFakeTimers()
    const fetchMock = stubFetch(okJson([]))

    renderHook(() => useAddressSearch('Kraków'))

    await act(async () => { await vi.advanceTimersByTimeAsync(499) })
    expect(fetchMock).not.toHaveBeenCalled()

    await act(async () => { await vi.advanceTimersByTimeAsync(1) })
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('does not query for inputs shorter than the minimum length', async () => {
    vi.useFakeTimers()
    const fetchMock = stubFetch(okJson([]))

    renderHook(() => useAddressSearch('ab'))

    await act(async () => { await vi.advanceTimersByTimeAsync(2000) })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('collapses rapid typing into a single trailing request for the last value', async () => {
    vi.useFakeTimers()
    const fetchMock = stubFetch(okJson([]))

    const { rerender } = renderHook(({ q }) => useAddressSearch(q), {
      initialProps: { q: 'Kr' },
    })
    rerender({ q: 'Kra' })
    rerender({ q: 'Kraków' })

    await act(async () => { await vi.advanceTimersByTimeAsync(500) })

    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(String(fetchMock.mock.calls[0][0])).toContain(encodeURIComponent('Kraków'))
  })

  it('builds the Nominatim URL with jsonv2 + result limit and maps rows to numeric results', async () => {
    vi.useFakeTimers()
    const fetchMock = stubFetch(
      okJson([
        { lat: '50.0614', lon: '19.9366', display_name: 'Kraków, Poland', extra: 'ignored' },
      ]),
    )

    const { result } = renderHook(() => useAddressSearch('Kraków'))
    await act(async () => { await vi.advanceTimersByTimeAsync(500) })

    const url = String(fetchMock.mock.calls[0][0])
    expect(url).toContain('format=jsonv2')
    expect(url).toContain('limit=5')
    expect(url).toContain(encodeURIComponent('Kraków'))

    expect(result.current.results).toEqual([
      { displayName: 'Kraków, Poland', latitude: 50.0614, longitude: 19.9366 },
    ])
    expect(result.current.isLoading).toBe(false)
    expect(result.current.error).toBe(false)
  })

  it('reports error and empties results on a non-2xx response (e.g. rate-limited)', async () => {
    vi.useFakeTimers()
    stubFetch(() => Promise.resolve({ ok: false, status: 429 } as unknown as Response))

    const { result } = renderHook(() => useAddressSearch('Kraków'))
    await act(async () => { await vi.advanceTimersByTimeAsync(500) })

    expect(result.current.error).toBe(true)
    expect(result.current.results).toEqual([])
    expect(result.current.isLoading).toBe(false)
  })

  it('reports error when the response body is not the expected shape', async () => {
    vi.useFakeTimers()
    stubFetch(okJson({ unexpected: true }))

    const { result } = renderHook(() => useAddressSearch('Kraków'))
    await act(async () => { await vi.advanceTimersByTimeAsync(500) })

    expect(result.current.error).toBe(true)
    expect(result.current.results).toEqual([])
  })

  it('does not surface an error when an in-flight request is superseded (abort)', async () => {
    vi.useFakeTimers()
    let resolveSecond: ((rows: unknown) => void) | null = null
    const fetchMock = vi.fn((url: string) => {
      if (String(url).includes(encodeURIComponent('Warszawa'))) {
        return new Promise<Response>((resolve) => {
          resolveSecond = (rows) => resolve({ ok: true, json: async () => rows } as unknown as Response)
        })
      }
      return new Promise<Response>(() => {})
    })
    vi.stubGlobal('fetch', fetchMock)

    const { result, rerender } = renderHook(({ q }) => useAddressSearch(q), {
      initialProps: { q: 'Kraków' },
    })
    await act(async () => { await vi.advanceTimersByTimeAsync(500) })

    rerender({ q: 'Warszawa' })
    await act(async () => { await vi.advanceTimersByTimeAsync(500) })

    await act(async () => {
      resolveSecond?.([{ lat: '52.2297', lon: '21.0122', display_name: 'Warszawa' }])
      await Promise.resolve()
    })

    expect(result.current.error).toBe(false)
    expect(result.current.results).toEqual([
      { displayName: 'Warszawa', latitude: 52.2297, longitude: 21.0122 },
    ])
  })
})
