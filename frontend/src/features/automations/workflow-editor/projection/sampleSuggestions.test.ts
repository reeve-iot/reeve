import { describe, expect, it } from 'vitest'
import { suggestFromSample } from './sampleSuggestions'

function read(text: string) {
  const reading = suggestFromSample(text)
  if (!reading.ok) throw new Error(reading.message)
  return reading.suggestions
}

const byPath = (text: string, path: string) => read(text).find((s) => s.path === path && s.mode === undefined)

describe('suggestFromSample', () => {
  it('refuses text that is not JSON, with the parser message and no suggestion', () => {
    const reading = suggestFromSample('{"count": 3,')
    expect(reading.ok).toBe(false)
    if (!reading.ok) expect(reading.message).toMatch(/^The sample is not valid JSON: /)
  })

  it('does not repair a near miss', () => {
    expect(suggestFromSample("{'count': 3}").ok).toBe(false)
  })

  it('types each scalar member by its JSON form', () => {
    const sample = '{"n": 3, "x": 2.5, "s": "text", "b": true, "t": "2026-10-18T10:00:00Z"}'
    expect(byPath(sample, '$.n')?.type).toBe('Int')
    expect(byPath(sample, '$.x')?.type).toBe('Number')
    expect(byPath(sample, '$.s')?.type).toBe('String')
    expect(byPath(sample, '$.b')?.type).toBe('Boolean')
    expect(byPath(sample, '$.t')?.type).toBe('DateTime')
  })

  it('does not take a date without a zone for a DateTime', () => {
    expect(byPath('{"d": "2026-10-18"}', '$.d')?.type).toBe('String')
  })

  it('gives a null member a path and no type', () => {
    const found = byPath('{"gone": null}', '$.gone')
    expect(found).toBeDefined()
    expect(found?.type).toBeUndefined()
  })

  it('offers an object member only as JSON text', () => {
    const found = read('{"o": {"a": 1}}').find((s) => s.path === '$.o')
    expect(found).toMatchObject({ type: 'String', mode: 'jsonText' })
    expect(read('{"o": {"a": 1}}').some((s) => s.path === '$.o.a')).toBe(true)
  })

  it('offers the whole root object as JSON text, named $ in jsonText mode', () => {
    expect(read('{"a": 1}')[0]).toMatchObject({ path: '$', type: 'String', mode: 'jsonText' })
  })

  it('reads an array of scalars with a wildcard into a collection of their term', () => {
    expect(byPath('{"tags": ["a", "b"]}', '$.tags[*]')?.type).toBe('Collection<String>')
  })

  it('makes an Int among Numbers a Number, and a null among them nullable', () => {
    expect(byPath('{"v": [1, 2.5]}', '$.v[*]')?.type).toBe('Collection<Number>')
    expect(byPath('{"v": [1, null]}', '$.v[*]')?.type).toBe('Collection<Int?>')
  })

  it('gives no type to an array whose elements disagree', () => {
    expect(byPath('{"v": [1, "a"]}', '$.v[*]')?.type).toBeUndefined()
  })

  it('reads a member of the objects in an array with a wildcard, one value per element', () => {
    const sample = '{"items": [{"name": "a", "n": 1}, {"name": "b"}]}'
    expect(byPath(sample, '$.items[*].name')?.type).toBe('Collection<String>')
    expect(byPath(sample, '$.items[*].n')?.type).toBe('Collection<Int>')
  })

  it('writes a member that is not an identifier in bracket form', () => {
    expect(read('{"a b": 1, "it\'s": 2}').map((s) => s.path).filter((path) => path !== '$')).toEqual(["$['a b']", "$['it\\'s']"])
  })

  it('reads a scalar sample at the root', () => {
    expect(read('42')).toEqual([{ path: '$', type: 'Int', mode: undefined, preview: '42' }])
  })

  it('stops at a bounded number of suggestions and says so', () => {
    const wide = JSON.stringify(Object.fromEntries(Array.from({ length: 80 }, (_, i) => [`k${i}`, i])))
    const reading = suggestFromSample(wide)
    expect(reading.ok && reading.suggestions.length).toBe(40)
    expect(reading.ok && reading.truncated).toBe(true)
  })
})
