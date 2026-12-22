import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { server } from '../test/server'
import { apiClient } from './api'
import { ApiError } from './http'
import { PLUGIN_TYPE_NOT_LOADED_ERROR_CODE, submitWhilePluginLoads } from './flowSubmitRetry'

const loading = () => new ApiError('loading', 503, PLUGIN_TYPE_NOT_LOADED_ERROR_CODE)
const noDelay = () => Promise.resolve()

function loadingResponse() {
  return HttpResponse.json(
    { status: 503, detail: 'Plugin type is installed but not loaded.', errorCode: PLUGIN_TYPE_NOT_LOADED_ERROR_CODE },
    { status: 503, headers: { 'Retry-After': '1' } },
  )
}

describe('submitWhilePluginLoads', () => {
  it('repeats a submit whose plugin is still loading until the server answers it', async () => {
    let calls = 0
    const answer = await submitWhilePluginLoads(async () => {
      calls++
      if (calls < 3) throw loading()
      return 'next step'
    }, noDelay)

    expect(answer).toBe('next step')
    expect(calls).toBe(3)
  })

  it('does not repeat a submit that failed for any other reason', async () => {
    let calls = 0
    const gone = new ApiError('expired', 410, 'CONFIG_FLOW_EXPIRED')
    await expect(
      submitWhilePluginLoads(async () => {
        calls++
        throw gone
      }, noDelay),
    ).rejects.toBe(gone)
    expect(calls).toBe(1)
  })

  it('keeps repeating for minutes, then gives up', async () => {
    let clock = 0
    let calls = 0
    const submit = async () => {
      calls++
      clock += 5_000
      throw loading()
    }

    await expect(
      submitWhilePluginLoads(submit, async (ms) => void (clock += ms), () => clock),
    ).rejects.toMatchObject({ errorCode: PLUGIN_TYPE_NOT_LOADED_ERROR_CODE })

    expect(clock).toBeGreaterThan(60_000)
    expect(clock).toBeLessThan(10 * 60_000)
    expect(calls).toBeGreaterThan(1)
  })
})

describe('flow submit endpoints', () => {
  it('a config-flow submit whose plugin type is still loading reaches the caller as the retried answer', async () => {
    let calls = 0
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () => {
        calls++
        return calls === 1 ? loadingResponse() : HttpResponse.json({ poll: true, pollIntervalMs: 2000, stepId: 'wait' })
      }),
    )

    const response = await apiClient.configFlow.submit('flow-1', { stepId: 'wait', answers: {} })

    expect(response.poll).toBe(true)
    expect(calls).toBe(2)
  })

  it('a repair-flow submit whose plugin type is still loading reaches the caller as the retried answer', async () => {
    let calls = 0
    server.use(
      http.post('/api/alerts/:issueId/repair/:flowId/submit', () => {
        calls++
        return calls === 1
          ? loadingResponse()
          : HttpResponse.json({
            step: null, done: true, retry: false, error: false, message: null, poll: false, pollIntervalMs: null, stepId: null,
          })
      }),
    )

    const response = await apiClient.repairs.submitRepairFlow('issue-1', 'flow-1', { stepId: 'confirm', answers: {} })

    expect(response.done).toBe(true)
    expect(calls).toBe(2)
  })
})
