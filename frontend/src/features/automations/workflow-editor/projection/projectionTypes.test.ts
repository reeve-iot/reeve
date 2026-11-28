import { describe, expect, it } from 'vitest'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../../test/portTypeVocabulary'
import { readServedPortTypes } from '../library/portTypes'
import { projectionScalars, projectionTypeMode, readProjectionType, writeProjectionType } from './projectionTypes'

const registry = readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY)

describe('projection types', () => {
  it('offers the library scalars the vocabulary holds and neither Json nor a host record', () => {
    expect(projectionScalars(registry).sort()).toEqual(['Boolean', 'DateTime', 'Int', 'Number', 'String'])
  })

  it('offers only what the served vocabulary holds', () => {
    const without = readServedPortTypes({
      ...SERVED_PORT_TYPE_VOCABULARY,
      types: SERVED_PORT_TYPE_VOCABULARY.types.filter((t) => t.name !== 'DateTime'),
    })
    expect(projectionScalars(without)).not.toContain('DateTime')
  })

  it('reads and writes a scalar, its nullable form and its collections', () => {
    for (const text of ['Int', 'Int?', 'Collection<String>', 'Collection<Number?>']) {
      const parts = readProjectionType(text, registry)
      expect(parts).toBeDefined()
      expect(writeProjectionType(parts!)).toBe(text)
    }
  })

  it('reads a term the picker cannot draw as nothing, leaving it for the server', () => {
    for (const text of ['Device', 'Collection<Device>', 'Collection<Int>?', 'Collection<Collection<Int>>', 'Map<String,Int>', 'Map<String,Int>?', 'Json', 'nonsense<', '']) {
      expect(readProjectionType(text, registry)).toBeUndefined()
    }
  })

  it('asks a type of a passthrough name, offers one on a parameter, and takes none on a closed term', () => {
    expect(projectionTypeMode(undefined)).toBe('required')
    expect(projectionTypeMode('$T')).toBe('optional')
    expect(projectionTypeMode('Collection<$T>')).toBe('optional')
    expect(projectionTypeMode('Number')).toBe('hidden')
    expect(projectionTypeMode('String?')).toBe('hidden')
  })
})
