import { describe, expect, it } from 'vitest'
import { definitionHoldsScriptBlock, describeUnavailableScriptBlock } from './scriptingSwitch'

describe('definitionHoldsScriptBlock', () => {
  it('finds a script block whose type id is written with a unicode escape, in a sub-canvas', () => {
    const definition = '{"nodes":[{"id":"t","blockTypeId":"TryCatch","subCanvases":{"Try":{"nodes":[{"id":"s","blockTypeId":"\\u0043SharpScript"}],"edges":[]}}}],"edges":[]}'

    expect(definition).toContain('\\u0043SharpScript')
    expect(definitionHoldsScriptBlock(definition)).toBe(true)
  })

  it('finds a script block whatever the casing of nodes, blockTypeId and subCanvases, as the server does', () => {
    const definition = JSON.stringify({
      Nodes: [{ Id: 't', BlockTypeId: 'TryCatch', SubCanvases: { Try: { NODES: [{ id: 's', BLOCKTYPEID: 'CSharpScript' }] } } }],
    })

    expect(definitionHoldsScriptBlock(definition)).toBe(true)
  })

  it('finds a script block named by the type alias', () => {
    expect(definitionHoldsScriptBlock(JSON.stringify({ nodes: [{ id: 's', type: 'CSharpScript' }] }))).toBe(true)
    expect(definitionHoldsScriptBlock(JSON.stringify({ nodes: [{ id: 's', Type: 'csharpscript' }] }))).toBe(true)
  })

  it('does not take a block that only names the script block in its configuration for one', () => {
    const definition = JSON.stringify({ nodes: [{ id: 'n', blockTypeId: 'SendNotification', configuration: { Title: 'CSharpScript' } }], edges: [] })

    expect(definitionHoldsScriptBlock(definition)).toBe(false)
  })
})

describe('describeUnavailableScriptBlock', () => {
  it('words a script block whatever the case of its id, and leaves any other block to the library', () => {
    expect(describeUnavailableScriptBlock({ blockTypeId: 'csharpscript' })?.title).toBe('C# script (scripting off)')
    expect(describeUnavailableScriptBlock({ blockTypeId: 'RetiredPluginBlock' })).toBeUndefined()
  })
})
