import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { server } from '../test/server'
import { apiRequest } from './http'
import { z } from 'zod'

const TEST_URL = '/api/validation-test'

describe('http.ts validation message extraction', () => {
  it('surfaces field-level errors from ASP.NET 400 ProblemDetails', async () => {
    server.use(
      http.post(TEST_URL, () =>
        HttpResponse.json(
          {
            title: 'One or more validation errors occurred.',
            status: 400,
            errors: {
              Name: ['Name is required.'],
              SortOrder: ['SortOrder must be a positive integer.'],
            },
          },
          { status: 400 },
        ),
      ),
    )

    const err = await apiRequest({ url: TEST_URL, method: 'POST' }, z.any()).catch((e) => e)
    expect(err.status).toBe(400)
    expect(err.message).toContain('Name: Name is required.')
    expect(err.message).toContain('SortOrder: SortOrder must be a positive integer.')
  })

  it('prefers `detail` over field-level errors', async () => {
    server.use(
      http.post(TEST_URL, () =>
        HttpResponse.json(
          {
            title: 'One or more validation errors occurred.',
            detail: 'Specific detail message.',
            status: 400,
            errors: {
              Name: ['Name is required.'],
            },
          },
          { status: 400 },
        ),
      ),
    )

    const err = await apiRequest({ url: TEST_URL, method: 'POST' }, z.any()).catch((e) => e)
    expect(err.status).toBe(400)
    expect(err.message).toBe('Specific detail message.')
  })

  it('surfaces 409 duplicate-name detail text', async () => {
    server.use(
      http.post(TEST_URL, () =>
        HttpResponse.json(
          {
            title: 'Conflict',
            detail: 'A room with that name already exists.',
            status: 409,
          },
          { status: 409 },
        ),
      ),
    )

    const err = await apiRequest({ url: TEST_URL, method: 'POST' }, z.any()).catch((e) => e)
    expect(err.status).toBe(409)
    expect(err.message).toBe('A room with that name already exists.')
  })

  it('falls back to title when no detail or errors present', async () => {
    server.use(
      http.post(TEST_URL, () =>
        HttpResponse.json(
          {
            title: 'Internal Server Error',
            status: 500,
          },
          { status: 500 },
        ),
      ),
    )

    const err = await apiRequest({ url: TEST_URL, method: 'POST' }, z.any()).catch((e) => e)
    expect(err.status).toBe(500)
    expect(err.message).toBe('Internal Server Error')
  })

  it('includes multiple field errors separated by semicolons', async () => {
    server.use(
      http.post(TEST_URL, () =>
        HttpResponse.json(
          {
            title: 'Validation error',
            status: 400,
            errors: {
              Name: ['Name is required.', 'Name must be at most 100 characters.'],
              Icon: ['Invalid icon value.'],
            },
          },
          { status: 400 },
        ),
      ),
    )

    const err = await apiRequest({ url: TEST_URL, method: 'POST' }, z.any()).catch((e) => e)
    expect(err.status).toBe(400)
    expect(err.message).toContain('Name: Name is required.')
    expect(err.message).toContain('Name: Name must be at most 100 characters.')
    expect(err.message).toContain('Icon: Invalid icon value.')
  })
})
