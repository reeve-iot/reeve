import { describe, expect, it } from 'vitest'
import { readProjectionCall, writeProjectionCall } from './projectionCall'

const call = { sourceNodeId: 'parse', output: 'Value', path: '$.count', type: 'Int', jsonText: false }

describe('projection calls', () => {
  it('writes jsonPath over the previous output with the path and the type', () => {
    expect(writeProjectionCall(call)).toEqual({ ok: true, body: 'jsonPath(${previous.parse.Value}, "$.count", "Int")' })
  })

  it('writes jsonPathText in JSON text mode', () => {
    expect(writeProjectionCall({ ...call, type: 'String', jsonText: true })).toEqual({
      ok: true, body: 'jsonPathText(${previous.parse.Value}, "$.count", "String")',
    })
  })

  it('reads back what it wrote', () => {
    for (const written of [call, { ...call, type: 'Collection<String>', path: '$.tags[*]', jsonText: true }]) {
      const result = writeProjectionCall(written)
      expect(result.ok && readProjectionCall(result.body)).toEqual(written)
    }
  })

  it('refuses a path or type with a quote or a backslash instead of escaping it', () => {
    expect(writeProjectionCall({ ...call, path: '$["a"]' }).ok).toBe(false)
    expect(writeProjectionCall({ ...call, type: 'Int\\' }).ok).toBe(false)
  })

  it('does not read any other expression as a projection call', () => {
    expect(readProjectionCall('${previous.parse.Value}')).toBeUndefined()
    expect(readProjectionCall('jsonPath(${trigger.x}, "$", "Int")')).toBeUndefined()
    expect(readProjectionCall('jsonPath(${previous.parse.Value}, "$", "Int") + 1')).toBeUndefined()
  })
})
