import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { screen, within } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import type { MappingProjection } from '@reeve-iot/workflow-core'
import type { WireProjectionControlContext } from '@reeve-iot/workflow-mui'
import { ApiError } from '../../../../lib/http'
import { render } from '../../../../test/render'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { ExpressionProjectionControl } from './ExpressionProjectionControl'
import { WireProjectionControl } from './WireProjectionControl'

type WireOverrides = Partial<Pick<WireProjectionControlContext, 'sourceType' | 'targetType' | 'sourceOutputName'>>

function WireHarness({ initial, onWrite, ...overrides }: WireOverrides & {
  initial?: MappingProjection
  onWrite: (projection: MappingProjection | null) => void
}) {
  const [projection, setProjection] = useState<MappingProjection | undefined>(initial)
  return (
    <EditorStoreBridge>
      <WireProjectionControl
        context={{
          placement: 'wire', edgeId: 'e1', targetNodeId: 'target', inputName: 'Amount', sourceNodeId: 'source',
          sourceOutputName: 'Payload', sourceType: 'Json?', targetType: 'Number', projection,
          onChange: (next) => { onWrite(next); setProjection(next ?? undefined) },
          ...overrides,
        }}
      />
    </EditorStoreBridge>
  )
}

const lastWrite = (spy: ReturnType<typeof vi.fn>) => spy.mock.calls.at(-1)?.[0] as MappingProjection | null

describe('the wire projection control', () => {
  it('writes the path the author types as the wire projection', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} />)

    await user.type(screen.getByRole('textbox', { name: 'Projection path' }), '$.count')

    expect(lastWrite(write)).toEqual({ path: '$.count' })
  })

  it('writes the jsonText mode when the toggle is on and drops it when off', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} targetType="String" initial={{ path: '$' }} />)

    await user.click(screen.getByRole('switch', { name: 'Read as JSON text' }))
    expect(lastWrite(write)).toEqual({ path: '$', mode: 'jsonText' })

    await user.click(screen.getByRole('switch', { name: 'Read as JSON text' }))
    expect(lastWrite(write)).toEqual({ path: '$' })
  })

  it('draws no type picker on a closed target term', () => {
    render(<WireHarness onWrite={vi.fn()} targetType="Number" initial={{ path: '$.n' }} />)

    expect(screen.queryByTestId('projection-type')).not.toBeInTheDocument()
  })

  it('requires a type on a target whose term the editor does not know, offering only library scalars', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} targetType={undefined} initial={{ path: '$.n' }} />)

    await user.click(within(screen.getByTestId('projection-type')).getByRole('combobox'))
    const offered = screen.getAllByRole('option').map((o) => o.textContent)

    expect(offered.sort()).toEqual(['Boolean', 'DateTime', 'Int', 'Number', 'String'])
    await user.click(screen.getByRole('option', { name: 'Int' }))
    expect(lastWrite(write)).toEqual({ path: '$.n', type: 'Int' })
  })

  it('composes a collection and a nullable level around the picked scalar', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} targetType="$T" initial={{ path: '$.tags[*]', type: 'String' }} />)

    await user.click(screen.getByRole('checkbox', { name: 'Collection' }))
    expect(lastWrite(write)).toEqual({ path: '$.tags[*]', type: 'Collection<String>' })

    await user.click(screen.getByRole('checkbox', { name: 'Nullable' }))
    expect(lastWrite(write)).toEqual({ path: '$.tags[*]', type: 'Collection<String?>' })
  })

  it('lets a parameter-typed target go without a type, and drops the key', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} targetType="$T" initial={{ path: '$.n', type: 'Int' }} />)

    await user.click(within(screen.getByTestId('projection-type')).getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'From the target' }))

    expect(lastWrite(write)).toEqual({ path: '$.n' })
  })

  it('turns the JSON text toggle into a String type where a type is asked for and none is set', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} targetType={undefined} initial={{ path: '$' }} />)

    await user.click(screen.getByRole('switch', { name: 'Read as JSON text' }))

    expect(lastWrite(write)).toEqual({ path: '$', mode: 'jsonText', type: 'String' })
  })

  it('shows a stored type it cannot draw as written, and clears it', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} targetType="Number" initial={{ path: '$.n', type: 'Device' }} />)

    expect(screen.getByTestId('projection-type-unreadable')).toHaveTextContent('Device')
    await user.click(screen.getByRole('button', { name: 'Clear type' }))
    expect(lastWrite(write)).toEqual({ path: '$.n' })
  })

  it('clears the whole projection', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<WireHarness onWrite={write} initial={{ path: '$.n' }} />)

    await user.click(screen.getByRole('button', { name: 'Clear projection' }))

    expect(lastWrite(write)).toBeNull()
  })

  it('warns that a wire from a source that is not Json takes no projection', () => {
    render(<WireHarness onWrite={vi.fn()} sourceType="String" sourceOutputName="Text" initial={{ path: '$' }} />)

    expect(screen.getByRole('alert')).toHaveTextContent('Text is not declared as a Json output')
  })

  describe('the server grading', () => {
    const analysis = {
      revision: 1,
      registryGeneration: 1,
      diagnostics: [{ ruleId: 'json-projection-invalid', message: 'A projection into Number needs a singular path.', nodeId: 'target', portName: 'Amount', canvasPath: [] }],
      nodes: [{
        canvasPath: [], nodeId: 'target', typeArguments: {},
        inputs: [{ name: 'Amount', declared: 'Number', effective: 'Number', state: 'bound' as const, unbound: [], projection: 'Number' }],
        outputs: [],
      }],
    }

    it('shows the findings and the term the server read the projection as, on the input it names', () => {
      seedWorkflowEditorStore({ analysis, revision: 1 })
      render(<WireHarness onWrite={vi.fn()} initial={{ path: '$.items[*]' }} />)

      expect(screen.getByTestId('projection-finding')).toHaveTextContent('A projection into Number needs a singular path.')
      expect(screen.getByTestId('projection-term')).toHaveTextContent('Number')
    })

    it('marks an answer older than the draft', () => {
      seedWorkflowEditorStore({ analysis, revision: 2 })
      render(<WireHarness onWrite={vi.fn()} initial={{ path: '$.items[*]' }} />)

      expect(screen.getByText('Graded before the latest edit.')).toBeInTheDocument()
    })

    it('shows nothing for another input, and says when the server could not answer', () => {
      seedWorkflowEditorStore({ analysis, revision: 1, analysisError: new Error('down') })
      render(<WireHarness onWrite={vi.fn()} initial={{ path: '$.n' }} inputName="Other" />)

      expect(screen.queryByTestId('projection-finding')).not.toBeInTheDocument()
      expect(screen.getByText('The server could not grade this draft.')).toBeInTheDocument()
    })

    it('says why when the server refused to analyse the draft, instead of that it could not grade', () => {
      const reason = "This workflow contains scripting blocks that require the 'workflows.scripting' permission."
      seedWorkflowEditorStore({ analysis, revision: 1, analysisError: new ApiError(reason, 403) })
      render(<WireHarness onWrite={vi.fn()} initial={{ path: '$.n' }} />)

      expect(screen.getByTestId('projection-refusal')).toHaveTextContent(reason)
      expect(screen.queryByText('The server could not grade this draft.')).not.toBeInTheDocument()
    })

    it('does not call a server fault a refusal', () => {
      seedWorkflowEditorStore({ analysis, revision: 1, analysisError: new ApiError('down', 503) })
      render(<WireHarness onWrite={vi.fn()} initial={{ path: '$.n' }} />)

      expect(screen.queryByTestId('projection-refusal')).not.toBeInTheDocument()
      expect(screen.getByText('The server could not grade this draft.')).toBeInTheDocument()
    })

    it('labels the findings as the saved mapping\'s while the dialog holds an edit that is not saved', () => {
      const edge = (projection: MappingProjection) => ({
        id: 'e1', sourceNodeId: 'source', targetNodeId: 'target',
        mappings: { Amount: { type: 'direct', sourceOutputName: 'Payload', projection } },
      })
      seedWorkflowEditorStore({ analysis, revision: 1, edges: [edge({ path: '$.items[*]' })] })
      const { unmount } = render(<WireHarness onWrite={vi.fn()} initial={{ path: '$.items[*]' }} />)
      expect(screen.queryByText(/for the saved mapping/)).not.toBeInTheDocument()
      unmount()

      render(<WireHarness onWrite={vi.fn()} initial={{ path: '$.other' }} />)
      expect(screen.getByText(/for the saved mapping/)).toBeInTheDocument()
    })
  })

  describe('the paste-sample assist', () => {
    async function openAssist(user: ReturnType<typeof setupUser>, sample: string) {
      await user.click(screen.getByRole('button', { name: 'Suggest from a sample' }))
      const box = screen.getByRole('textbox', { name: 'Sample JSON' })
      await user.click(box)
      await user.paste(sample)
      await user.click(screen.getByRole('button', { name: 'Suggest paths' }))
    }

    it('refuses a sample that is not JSON with a message and proposes nothing', async () => {
      const user = setupUser()
      const write = vi.fn()
      render(<WireHarness onWrite={write} targetType={undefined} />)

      await openAssist(user, '{"count": 3,')

      expect(screen.getByTestId('projection-sample-error')).toHaveTextContent('not valid JSON')
      expect(screen.queryByTestId('projection-suggestions')).not.toBeInTheDocument()
      expect(write).not.toHaveBeenCalled()
    })

    it('proposes the paths of a sample and writes the one picked, with its type', async () => {
      const user = setupUser()
      const write = vi.fn()
      render(<WireHarness onWrite={write} targetType={undefined} />)

      await openAssist(user, '{"count": 3, "tags": ["a"]}')
      await user.click(screen.getByRole('button', { name: 'Use $.tags[*]' }))

      expect(lastWrite(write)).toEqual({ path: '$.tags[*]', type: 'Collection<String>' })
      expect(screen.getByRole('textbox', { name: 'Projection path' })).toHaveValue('$.tags[*]')
    })

    it('writes the path and not the type where the target term is closed', async () => {
      const user = setupUser()
      const write = vi.fn()
      render(<WireHarness onWrite={write} targetType="Number" />)

      await openAssist(user, '{"count": 3}')
      await user.click(screen.getByRole('button', { name: 'Use $.count' }))

      expect(lastWrite(write)).toEqual({ path: '$.count' })
    })

    it('writes the jsonText mode for an object proposed as text', async () => {
      const user = setupUser()
      const write = vi.fn()
      render(<WireHarness onWrite={write} targetType="String" />)

      await openAssist(user, '{"o": {"a": 1}}')
      await user.click(screen.getByRole('button', { name: 'Use $.o as JSON text' }))

      expect(lastWrite(write)).toEqual({ path: '$.o', mode: 'jsonText' })
    })
  })
})

function ExpressionHarness({ body = '', outputs, targetType = 'Number', onWrite }: {
  body?: string
  outputs?: { sourceNodeId: string; name: string; type: string }[]
  targetType?: string
  onWrite: (body: string) => void
}) {
  const [current, setCurrent] = useState(body)
  return (
    <EditorStoreBridge>
      <ExpressionProjectionControl
        nodeId="target" portName="Amount" targetType={targetType} expressionBody={current}
        jsonOutputs={outputs ?? [{ sourceNodeId: 'parse', name: 'Value', type: 'Json?' }]}
        onExpressionChange={(next) => { onWrite(next); setCurrent(next) }}
      />
    </EditorStoreBridge>
  )
}

describe('the expression projection control', () => {
  it('writes a jsonPath call over the Json output once there is a path and a type', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<ExpressionHarness onWrite={write} />)

    const button = screen.getByRole('button', { name: 'Write expression' })
    expect(button).toBeDisabled()
    await user.type(screen.getByRole('textbox', { name: 'Projection path' }), '$.count')
    expect(button).toBeEnabled()
    await user.click(button)

    expect(write).toHaveBeenCalledWith('jsonPath(${previous.parse.Value}, "$.count", "Number")')
  })

  it('writes jsonPathText in JSON text mode, with a String type', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<ExpressionHarness onWrite={write} targetType="String" />)

    await user.type(screen.getByRole('textbox', { name: 'Projection path' }), '$.o')
    await user.click(screen.getByRole('switch', { name: 'Read as JSON text' }))
    await user.click(screen.getByRole('button', { name: 'Write expression' }))

    expect(write).toHaveBeenCalledWith('jsonPathText(${previous.parse.Value}, "$.o", "String")')
  })

  it('reads back a call it wrote, so an edit starts from it', () => {
    render(<ExpressionHarness onWrite={vi.fn()} body={'jsonPath(${previous.parse.Value}, "$.tags[*]", "Collection<String>")'} />)

    expect(screen.getByRole('textbox', { name: 'Projection path' })).toHaveValue('$.tags[*]')
    expect(screen.getByRole('checkbox', { name: 'Collection' })).toBeChecked()
  })

  it('says writing replaces an expression it does not read as a projection call', () => {
    render(<ExpressionHarness onWrite={vi.fn()} body={'${previous.parse.Value} + 1'} />)

    expect(screen.getByText('Writing replaces the expression above.')).toBeInTheDocument()
  })

  it('offers a choice among several Json outputs and writes the chosen one', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<ExpressionHarness onWrite={write} outputs={[
      { sourceNodeId: 'parse', name: 'Value', type: 'Json?' },
      { sourceNodeId: 'http', name: 'Body', type: 'Json' },
    ]} />)

    await user.click(screen.getByRole('combobox', { name: 'Json output' }))
    await user.click(screen.getByRole('option', { name: 'http.Body' }))
    await user.type(screen.getByRole('textbox', { name: 'Projection path' }), '$.n')
    await user.click(screen.getByRole('button', { name: 'Write expression' }))

    expect(write).toHaveBeenCalledWith('jsonPath(${previous.http.Body}, "$.n", "Number")')
  })

  it('refuses a path with a quote and writes nothing', async () => {
    const user = setupUser()
    const write = vi.fn()
    render(<ExpressionHarness onWrite={write} />)

    await user.click(screen.getByRole('textbox', { name: 'Projection path' }))
    await user.paste('$["a"]')
    await user.click(screen.getByRole('button', { name: 'Write expression' }))

    expect(screen.getByTestId('projection-expression-refusal')).toBeInTheDocument()
    expect(write).not.toHaveBeenCalled()
  })

  it('shows the term the server reads the expression as', () => {
    seedWorkflowEditorStore({
      revision: 1,
      analysis: {
        revision: 1, registryGeneration: 1, diagnostics: [],
        nodes: [{
          canvasPath: [], nodeId: 'target', typeArguments: {},
          inputs: [{ name: 'Amount', declared: 'Number', effective: 'Number', state: 'bound', unbound: [], expression: 'Number' }],
          outputs: [],
        }],
      },
    })
    render(<ExpressionHarness onWrite={vi.fn()} />)

    expect(screen.getByTestId('projection-expression-term')).toHaveTextContent('Number')
  })
})

describe('the expression projection control over named blocks', () => {
  it('lists a source by its name, and an unnamed one by its id', async () => {
    seedWorkflowEditorStore({
      nodes: [
        { id: 'parse', blockTypeId: 'ParseJson', displayName: 'Read the meter', position: { x: 0, y: 0 }, configuration: {} },
        { id: 'other', blockTypeId: 'ParseJson', position: { x: 0, y: 0 }, configuration: {} },
      ],
    })
    const user = setupUser()
    render(<ExpressionHarness onWrite={vi.fn()} outputs={[
      { sourceNodeId: 'parse', name: 'Value', type: 'Json?' }, { sourceNodeId: 'other', name: 'Value', type: 'Json?' },
    ]} />)

    await user.click(screen.getByRole('combobox', { name: 'Json output' }))

    expect(screen.getByRole('option', { name: 'Read the meter.Value' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'other.Value' })).toBeInTheDocument()
  })
})
