import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { server } from '../test/server'
import { apiClient } from './api'
import { ApiError } from './http'
import { FLOW_OWNER_BUSY_ERROR_CODE, PLUGIN_TYPE_NOT_LOADED_ERROR_CODE, submitWhileFlowUnavailable } from './flowSubmitRetry'

const busy = () => new ApiError('busy', 503, FLOW_OWNER_BUSY_ERROR_CODE)
const noDelay = () => Promise.resolve()

function busyResponse() {
  return HttpResponse.json(
    { status: 503, detail: 'The server running this flow is busy.', errorCode: FLOW_OWNER_BUSY_ERROR_CODE },
    { status: 503, headers: { 'Retry-After': '1' } },
  )
}

describe('submitWhileFlowUnavailable', () => {
  it('repeats a busy submit until the server answers it', async () => {
    let calls = 0
    const answer = await submitWhileFlowUnavailable(async () => {
      calls++
      if (calls < 3) throw busy()
      return 'next step'
    }, noDelay)

    expect(answer).toBe('next step')
    expect(calls).toBe(3)
  })

  it('does not repeat a submit that failed for any other reason', async () => {
    let calls = 0
    const gone = new ApiError('expired', 410, 'CONFIG_FLOW_EXPIRED')
    await expect(
      submitWhileFlowUnavailable(async () => {
        calls++
        throw gone
      }, noDelay),
    ).rejects.toBe(gone)
    expect(calls).toBe(1)
  })

  it('keeps repeating for as long as a replica may take to stop, then gives up', async () => {
    let clock = 0
    let calls = 0
    const submit = async () => {
      calls++
      clock += 5_000
      throw busy()
    }

    await expect(
      submitWhileFlowUnavailable(submit, async (ms) => void (clock += ms), () => clock),
    ).rejects.toMatchObject({ errorCode: FLOW_OWNER_BUSY_ERROR_CODE })

    const stopAndLeaseExpiryMs = 214_000 + 30_000
    expect(clock).toBeGreaterThan(stopAndLeaseExpiryMs)
    expect(clock).toBeLessThan(10 * 60_000)
    expect(calls).toBeGreaterThan(1)
  })
})

describe('flow submit endpoints', () => {
  it('a config-flow submit answered busy reaches the caller as the retried answer', async () => {
    let calls = 0
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () => {
        calls++
        return calls === 1 ? busyResponse() : HttpResponse.json({ poll: true, pollIntervalMs: 2000, stepId: 'wait' })
      }),
    )

    const response = await apiClient.configFlow.submit('flow-1', { stepId: 'wait', answers: {} })

    expect(response.poll).toBe(true)
    expect(calls).toBe(2)
  })

  it('a config-flow submit whose plugin type is still loading reaches the caller as the retried answer', async () => {
    let calls = 0
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () => {
        calls++
        return calls === 1
          ? HttpResponse.json(
              { status: 503, detail: 'Plugin type is installed but not loaded.', errorCode: PLUGIN_TYPE_NOT_LOADED_ERROR_CODE },
              { status: 503 },
            )
          : HttpResponse.json({ step: { id: 'next', title: 'Next', mode: 'Form', allowBack: false } })
      }),
    )

    const response = await apiClient.configFlow.submit('flow-1', { stepId: 'first', answers: {} })

    expect(response.step?.id).toBe('next')
    expect(calls).toBe(2)
  })

  it('a repair-flow submit answered busy reaches the caller as the retried answer', async () => {
    let calls = 0
    server.use(
      http.post('/api/alerts/:issueId/repair/:flowId/submit', () => {
        calls++
        return calls === 1
          ? busyResponse()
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
