import { act, cleanup, render, screen } from '@testing-library/react'
import { useEffect } from 'react'
import { RouterProvider, createMemoryRouter, useParams } from 'react-router-dom'
import { afterEach, describe, expect, it } from 'vitest'
import { RemountByParam } from './RemountByParam'

afterEach(cleanup)

function makeProbe(log: string[]) {
  return function Probe() {
    const { id } = useParams()
    useEffect(() => {
      log.push(`mount:${id}`)
      return () => {
        log.push(`unmount:${id}`)
      }
      // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [])
    return <div>id:{id}</div>
  }
}

describe('RemountByParam', () => {
  it('remounts children when the keyed route param changes', async () => {
    const log: string[] = []
    const Probe = makeProbe(log)
    const router = createMemoryRouter(
      [{ path: '/x/:id', element: <RemountByParam param="id"><Probe /></RemountByParam> }],
      { initialEntries: ['/x/a'] },
    )
    render(<RouterProvider router={router} />)
    expect(await screen.findByText('id:a')).toBeInTheDocument()
    expect(log).toEqual(['mount:a'])

    await act(async () => {
      await router.navigate('/x/b')
    })
    expect(await screen.findByText('id:b')).toBeInTheDocument()
    expect(log).toEqual(['mount:a', 'unmount:a', 'mount:b'])
  })

  it('control: WITHOUT the wrapper the reused route element does NOT remount on a param change', async () => {
    const log: string[] = []
    const Probe = makeProbe(log)
    const router = createMemoryRouter([{ path: '/x/:id', element: <Probe /> }], {
      initialEntries: ['/x/a'],
    })
    render(<RouterProvider router={router} />)
    expect(await screen.findByText('id:a')).toBeInTheDocument()

    await act(async () => {
      await router.navigate('/x/b')
    })
    expect(await screen.findByText('id:b')).toBeInTheDocument()
    expect(log).toEqual(['mount:a'])
  })
})
