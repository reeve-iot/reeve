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

  it('says so when the list cannot be read', async () => {
    server.use(http.get('/api/scenes/:id/dependents', () => new HttpResponse(null, { status: 500 })))

    render(<Dependents object="scene" id="33333333-3333-4333-8333-333333333333" />)

    expect(await screen.findByText('What uses this could not be checked.')).toBeInTheDocument()
  })
})
