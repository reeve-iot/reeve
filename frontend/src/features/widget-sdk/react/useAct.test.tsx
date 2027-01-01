import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { setupUser } from '../../../test/userEvent'
import { useAct } from './useAct'

const scene = '00000000-0000-4000-8000-000000000900'
const notified = vi.fn()

beforeEach(() => window.addEventListener('reeve:notification', notified))
afterEach(() => {
  window.removeEventListener('reeve:notification', notified)
  notified.mockReset()
})

function Scene({ onError, onDone }: { onError: 'notify' | 'inline'; onDone: (count: number) => void }) {
  const { act, isPending, error } = useAct({ onError })
  return (
    <>
      <button
        type="button"
        disabled={isPending}
        onClick={() =>
          act(
            { kind: 'activateScene', sceneId: scene },
            { onSuccess: (response) => onDone(response.dispatchedActionCount) },
          )
        }
      >
        Run
      </button>
      {error && <p role="alert">{(error as Error & { status?: number }).status}</p>}
    </>
  )
}

const run = async () => {
  await setupUser().click(screen.getByRole('button', { name: 'Run' }))
}

describe('useAct', () => {
  it('hands the response to the caller', async () => {
    server.use(
      http.post('/api/scenes/:id/activate', () =>
        HttpResponse.json({ dispatchedActionCount: 3, skippedActions: [] }),
      ),
    )
    const done = vi.fn()
    render(<Scene onError="inline" onDone={done} />)

    await run()

    await waitFor(() => expect(done).toHaveBeenCalledWith(3))
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it.each([
    ['inline', 0],
    ['notify', 1],
  ] as const)('in the %s mode raises %i notifications and keeps the error', async (onError, count) => {
    server.use(http.post('/api/scenes/:id/activate', () => new HttpResponse(null, { status: 500 })))
    const done = vi.fn()
    render(<Scene onError={onError} onDone={done} />)

    await run()

    expect(await screen.findByRole('alert')).toHaveTextContent('500')
    await settleQueries(queryClient)
    expect(notified).toHaveBeenCalledTimes(count)
    expect(done).not.toHaveBeenCalled()
  })
})
