import { http, HttpResponse } from 'msw'
import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { server } from '../test/server'
import { render } from '../test/render'
import { Dependents } from './Dependents'

describe('Dependents', () => {
  it.each([
    ['scene', '/api/scenes/:id/dependents'],
    ['workflow', '/api/workflows/:id/dependents'],
    ['geofence', '/api/geofences/:id/dependents'],
  ] as const)('lists what deleting a %s breaks', async (object, url) => {
    server.use(http.get(url, () => HttpResponse.json([
      { kind: 'automation', id: '11111111-1111-4111-8111-111111111111', name: 'Arrival' },
      { kind: 'workflow', id: '22222222-2222-4222-8222-222222222222', name: 'Leaving' },
    ])))

    render(<Dependents object={object} id="33333333-3333-4333-8333-333333333333" />)

    expect(await screen.findByText('Automation “Arrival”')).toBeInTheDocument()
    expect(screen.getByText('Workflow “Leaving”')).toBeInTheDocument()
  })

  it('keeps what blocks the deletion apart from what deleting breaks', async () => {
    server.use(http.get('/api/workflows/:id/dependents', () => HttpResponse.json([
      { kind: 'automation', id: '11111111-1111-4111-8111-111111111111', name: 'Arrival', blocksDeletion: true },
      { kind: 'workflow', id: '22222222-2222-4222-8222-222222222222', name: 'Leaving', blocksDeletion: false },
    ])))

    render(<Dependents object="workflow" id="33333333-3333-4333-8333-333333333333" />)

    const [usedBy, breaks] = await screen.findAllByRole('note')
    expect(usedBy).toHaveTextContent('Used by')
    expect(usedBy).toHaveTextContent('Automation “Arrival”')
    expect(usedBy).toHaveTextContent('A workflow that an automation runs directly cannot be deleted.')
    expect(breaks).toHaveTextContent('Deleting it breaks')
    expect(breaks).toHaveTextContent('Workflow “Leaving”')
    expect(breaks).not.toHaveTextContent('Arrival')
  })

  it('says so when the list cannot be read', async () => {
    server.use(http.get('/api/scenes/:id/dependents', () => new HttpResponse(null, { status: 500 })))

    render(<Dependents object="scene" id="33333333-3333-4333-8333-333333333333" />)

    expect(await screen.findByText('What uses this could not be checked.')).toBeInTheDocument()
  })
})
