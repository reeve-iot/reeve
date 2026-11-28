import { describe, expect, it } from 'vitest'
import { ApiError } from '../../../lib/http'
import { asRelocateConflict } from './deploymentErrors'

describe('asRelocateConflict — relocate 409 taxonomy', () => {
  it('classifies NotMutable from errorCode (ProblemDetails)', () => {
    const err = new ApiError('conflict', 409, 'NotMutable', {
      detail: 'A mutation is in progress.',
    })
    const conflict = asRelocateConflict(err)
    expect(conflict!.code).toBe('NotMutable')
    expect(conflict!.message).toMatch(/update or another mutation/i)
  })

  it('classifies SelectorNotRepresentable from errorCode', () => {
    const err = new ApiError('conflict', 409, 'SelectorNotRepresentable', { detail: 'bad selector' })
    expect(asRelocateConflict(err)!.code).toBe('SelectorNotRepresentable')
  })

  it('classifies AdoptedClaimNotRelocatable from errorCode', () => {
    const err = new ApiError('conflict', 409, 'AdoptedClaimNotRelocatable', { detail: 'adopted claim' })
    const conflict = asRelocateConflict(err)
    expect(conflict!.code).toBe('AdoptedClaimNotRelocatable')
    expect(conflict!.message).toMatch(/adopted/i)
  })

  it('falls back to the ProblemDetails detail for an UNRECOGNIZED 409 code (not a canned generic string)', () => {
    const err = new ApiError(
      'Node pool is cordoned for maintenance — retry after the drain window.',
      409,
      'SomeBrandNewBackendCode',
      { detail: 'Node pool is cordoned for maintenance — retry after the drain window.' },
    )
    const conflict = asRelocateConflict(err)
    expect(conflict!.code).toBe('Unknown')
    expect(conflict!.message).toBe('Node pool is cordoned for maintenance — retry after the drain window.')
    expect(conflict!.message).not.toMatch(/could not be planned or applied/i)
  })

  it('returns null for a non-409 error (caller uses its own fallback)', () => {
    expect(asRelocateConflict(new ApiError('boom', 500, undefined, {}))).toBeNull()
    expect(asRelocateConflict(new Error('nope'))).toBeNull()
  })
})
