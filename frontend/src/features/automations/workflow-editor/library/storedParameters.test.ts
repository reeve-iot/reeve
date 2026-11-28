import { describe, expect, it } from 'vitest'
import { readStoredParameters } from './storedParameters'

describe('readStoredParameters', () => {
  it('reads the named entries of a stored list', () => {
    const read = readStoredParameters(JSON.stringify([{ name: 'Room', displayName: 'Room', type: 'String', isRequired: true }]))
    expect(read.map((p) => p.name)).toEqual(['Room'])
  })

  it.each([
    ['no text', null],
    ['text that is not JSON', '[{'],
    ['a value that is not a list', '{"name":"Room"}'],
  ])('reads %s as no parameters', (_label, json) => {
    expect(readStoredParameters(json)).toEqual([])
  })

  it('drops entries a parameter cannot be drawn from', () => {
    const read = readStoredParameters(JSON.stringify([null, 3, { displayName: 'No name' }, { name: 'Level', type: 'Number' }]))
    expect(read.map((p) => p.name)).toEqual(['Level'])
  })
})
