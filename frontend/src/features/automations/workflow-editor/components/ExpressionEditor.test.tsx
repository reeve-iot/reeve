import React, { useState } from 'react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { flushPending } from '../../../../test/settle'
import { clearExpressionText, expressionText, findExpressionField, selectExpressionText } from '../../../../test/expressionField'
import { ExpressionEditor, type ExpressionAutocompleteNode } from './ExpressionEditor'
import { PortValueEditor } from './PortValueEditor'
import type { PreviewOutcome } from './ExpressionEditor'
import { describePreviousReads, previousReadProblem, type UpstreamNode } from '../library/upstreamOutputs'

function ControlledExpressionEditor(
  props: Omit<React.ComponentProps<typeof ExpressionEditor>, 'value' | 'onChange'> & {
    initialValue?: string
  },
) {
  const [value, setValue] = useState(props.initialValue ?? '')
  return <ExpressionEditor {...props} value={value} onChange={setValue} />
}

const acceptAnything = async (): Promise<PreviewOutcome> => ({ ok: true, value: null, type: 'Null' })

const workflowContextSchema: ExpressionAutocompleteNode[] = [
  { name: 'trigger', type: 'namespace', children: null },
  {
    name: 'now',
    type: 'DateTime',
    children: [
      ...['year', 'month', 'day', 'hour', 'minute', 'second', 'dayofweek', 'epoch'].map((name) => ({ name, type: 'Int' })),
      ...['localyear', 'localmonth', 'localday', 'localhour', 'localminute', 'localsecond', 'localdayofweek']
        .map((name) => ({ name, type: 'Int' })),
      { name: 'iso', type: 'String' },
      { name: 'localiso', type: 'String' },
    ],
  },
  { name: 'parameter', type: 'namespace', children: null },
  { name: 'previous', type: 'namespace', children: null },
  { name: 'helper', type: 'namespace', children: null },
]

const wiredRead: UpstreamNode = {
  id: 'readTemperature', label: 'Get Property', referenceable: true, outputs: [{ name: 'Value', type: 'Number' }],
}

const variableReads = (body: string) => [...body.matchAll(/\$\{([^}]*)\}/g)].map(([, path = '']) => path)


const readerOf = (output: UpstreamNode['outputs'][number]): UpstreamNode => ({
  id: 'readTemperature', label: 'Get Property', referenceable: true, outputs: [output],
})

const shownPlaceholder = async () => (await findExpressionField()).getAttribute('aria-placeholder') ?? ''

async function placeholderFor(upstream: readonly UpstreamNode[]): Promise<string> {
  const { unmount } = render(<ExpressionEditor value="" onChange={vi.fn()} upstream={upstream} debounceMs={0} previewFn={acceptAnything} />)
  const placeholder = await shownPlaceholder()
  unmount()
  return placeholder
}


describe('ExpressionEditor', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  describe('PortValueEditor mode toggle', () => {
    it('renders three mode buttons: Value, Expression, and Connection', () => {
      render(
        <PortValueEditor
          fieldName="Threshold"
          label="Threshold"
          rawValue=""
          onChange={vi.fn()}
          hasConnection={false}
        />,
      )

      expect(screen.getByTestId('mode-value-Threshold')).toBeInTheDocument()
      expect(screen.getByTestId('mode-expression-Threshold')).toBeInTheDocument()
      expect(screen.getByTestId('mode-connection-Threshold')).toBeInTheDocument()
    })

    it('starts in Value mode by default and switches to Expression mode on click', async () => {
      const user = setupUser()
      const onChange = vi.fn()

      render(
        <PortValueEditor
          fieldName="Threshold"
          label="Threshold"
          rawValue=""
          onChange={onChange}
          hasConnection={false}
        />,
      )

      expect(screen.getByTestId('port-value-input-Threshold')).toBeInTheDocument()
      expect(screen.queryByTestId('expression-editor')).not.toBeInTheDocument()

      await user.click(screen.getByTestId('mode-expression-Threshold'))

      expect(screen.getByTestId('expression-editor')).toBeInTheDocument()
      expect(screen.queryByTestId('port-value-input-Threshold')).not.toBeInTheDocument()
    })

    it('Connection mode button is disabled when hasConnection is false', () => {
      render(
        <PortValueEditor
          fieldName="Threshold"
          label="Threshold"
          rawValue=""
          onChange={vi.fn()}
          hasConnection={false}
        />,
      )

      expect(screen.getByTestId('mode-connection-Threshold')).toBeDisabled()
    })

    it('starts in Connection mode and shows connection message when hasConnection is true', () => {
      render(
        <PortValueEditor
          fieldName="Threshold"
          label="Threshold"
          rawValue=""
          onChange={vi.fn()}
          hasConnection={true}
        />,
      )

      expect(screen.getByText(/driven by an incoming connection/i)).toBeInTheDocument()
    })
  })

  describe('Autocomplete suggestions', () => {
    const schema: ExpressionAutocompleteNode[] = [
      { name: 'device', type: 'namespace', children: [] },
      { name: 'trigger', type: 'namespace', children: [] },
      { name: 'now', type: 'DateTime', children: [] },
    ]

    it('shows `device` suggestion when user types `${dev`', async () => {
      const user = setupUser()
      const noop = async (): Promise<PreviewOutcome> => ({ ok: true, value: null, type: 'Null' })

      render(
        <ControlledExpressionEditor
          schema={schema}
          debounceMs={0}
          previewFn={noop}
        />,
      )

      await user.type(await findExpressionField(), '${{dev')

      await waitFor(() => {
        expect(screen.getByTestId('expression-autocomplete-item-device')).toBeInTheDocument()
      })
    })

    it('shows all namespace suggestions when user types `${`', async () => {
      const user = setupUser()
      const noop = async (): Promise<PreviewOutcome> => ({ ok: true, value: null, type: 'Null' })

      render(
        <ControlledExpressionEditor
          schema={schema}
          debounceMs={0}
          previewFn={noop}
        />,
      )

      await user.type(await findExpressionField(), '${{')


      await waitFor(() => {
        expect(screen.getByTestId('expression-autocomplete-item-device')).toBeInTheDocument()
        expect(screen.getByTestId('expression-autocomplete-item-trigger')).toBeInTheDocument()
        expect(screen.getByTestId('expression-autocomplete-item-now')).toBeInTheDocument()
      })
    })

    it('hides autocomplete when no `${` is present in the input', () => {
      render(
        <ExpressionEditor
          value="1 + 2"
          onChange={vi.fn()}
          schema={schema}
          debounceMs={0}
          previewFn={async () => ({ ok: true, value: 3, type: 'Number' })}
        />,
      )

      expect(screen.queryByTestId('expression-autocomplete')).not.toBeInTheDocument()
    })
  })

  describe('Placeholder', () => {
    it('reads the first block wired before the field that an expression can name', async () => {
      const unnamed: UpstreamNode = {
        id: 'get-1', label: 'Get State', referenceable: false, outputs: [{ name: 'Value', type: 'Number' }],
      }
      const upstream = [unnamed, wiredRead]

      render(<ControlledExpressionEditor upstream={upstream} debounceMs={0} previewFn={acceptAnything} />)

      const placeholder = await shownPlaceholder()
      expect(previousReadProblem(placeholder, upstream)).toBeNull()
      expect(describePreviousReads(placeholder, upstream)).toEqual(['Get Property → Value'])
    })

    it.each([
      ['Number', '${previous.readTemperature.Value} > 0'],
      ['Int', '${previous.readTemperature.Value} > 0'],
      ['Boolean', '${previous.readTemperature.Value} == true'],
    ])('compares a wired %s output in a form that types as a condition', async (type, expected) => {
      expect(await placeholderFor([readerOf({ name: 'Value', type })])).toBe(expected)
    })

    it.each([
      ['String', { name: 'Status', type: 'String' }],
      ['nullable Number', { name: 'Value', type: 'Number?' }],
      ['nullable Int', { name: 'Value', type: 'Int?' }],
      ['nullable Boolean', { name: 'Value', type: 'Boolean?' }],
      ['Json', { name: 'Body', type: 'Json' }],
      ['DateTime', { name: 'At', type: 'DateTime' }],
      ['type alias', { name: 'Value', type: 'number' }],
      ['unresolved type', { name: 'Value' }],
      ['name with a hyphen', { name: 'temp-c', type: 'Number' }],
      ['name with a space', { name: 'temp c', type: 'Number' }],
      ['name with an astral letter', { name: 'temp\u{10400}', type: 'Number' }],
    ])('falls back to the clock for a wired output it cannot compare safely: %s', async (_case, output) => {
      const upstream = [readerOf(output)]

      const placeholder = await placeholderFor(upstream)

      expect(describePreviousReads(placeholder, upstream)).toEqual([])
      expect(placeholder).toBe(await placeholderFor([]))
    })

    it('passes over an output it cannot compare to a later one it can', async () => {
      const upstream: UpstreamNode[] = [{
        id: 'setLamp', label: 'Set Property', referenceable: true,
        outputs: [{ name: 'Status', type: 'String' }, { name: 'Applied', type: 'Boolean' }],
      }]

      expect(describePreviousReads(await placeholderFor(upstream), upstream)).toEqual(['Set Property → Applied'])
    })

    it('reads only paths the context schema offers when no block is wired before the field', async () => {
      const user = setupUser()
      render(<ControlledExpressionEditor schema={workflowContextSchema} upstream={[]} debounceMs={0} previewFn={acceptAnything} />)
      const textarea = await findExpressionField()
      const reads = variableReads(await shownPlaceholder())
      expect(reads.length).toBeGreaterThan(0)

      for (const path of reads) {
        const segments = path.split('.')
        const leaf = segments.pop()!
        clearExpressionText(textarea)
        await user.type(textarea, '${{' + segments.map((s) => `${s}.`).join(''))
        expect(await screen.findByTestId(`expression-autocomplete-item-${leaf}`)).toBeInTheDocument()
      }
    })
  })

  describe('Inserting into the field', () => {
    it('returns focus to the field after Insert value, so a typed space follows the reference once', async () => {
      const user = setupUser()
      render(<ControlledExpressionEditor upstream={[wiredRead]} debounceMs={0} previewFn={acceptAnything} />)

      await user.click(screen.getByTestId('expression-insert-value'))
      await user.click(await screen.findByTestId('expression-insert-readTemperature-Value'))
      await user.keyboard(' ')

      expect(await findExpressionField()).toHaveFocus()
      expect(expressionText(await findExpressionField())).toBe('${previous.readTemperature.Value} ')
    })

    it('places the caret right after a reference inserted before existing text', async () => {
      const user = setupUser()
      render(
        <ControlledExpressionEditor initialValue=" > 21" upstream={[wiredRead]} debounceMs={0} previewFn={acceptAnything} />,
      )
      await user.click(await findExpressionField())
      selectExpressionText(await findExpressionField(), 0)

      await user.click(screen.getByTestId('expression-insert-value'))
      await user.click(await screen.findByTestId('expression-insert-readTemperature-Value'))
      await user.keyboard('1')

      expect(expressionText(await findExpressionField())).toBe('${previous.readTemperature.Value}1 > 21')
    })

    it('replaces the selected text with the reference', async () => {
      const user = setupUser()
      render(
        <ControlledExpressionEditor initialValue="x > 21" upstream={[wiredRead]} debounceMs={0} previewFn={acceptAnything} />,
      )
      await user.click(await findExpressionField())
      selectExpressionText(await findExpressionField(), 0, 1)

      await user.click(screen.getByTestId('expression-insert-value'))
      await user.click(await screen.findByTestId('expression-insert-readTemperature-Value'))
      await user.keyboard(' ')

      expect(expressionText(await findExpressionField())).toBe('${previous.readTemperature.Value}  > 21')
    })

    it('gives the focus back to Insert value when the menu is dismissed without a pick', async () => {
      const user = setupUser()
      render(<ControlledExpressionEditor upstream={[wiredRead]} debounceMs={0} previewFn={acceptAnything} />)

      await user.click(screen.getByTestId('expression-insert-value'))
      await screen.findByTestId('expression-insert-readTemperature-Value')
      await user.keyboard('{Escape}')

      await waitFor(() => expect(screen.getByTestId('expression-insert-value')).toHaveFocus())
      expect(expressionText(await findExpressionField())).toBe('')
    })

    it('keeps typing in the field after an autocomplete suggestion is picked', async () => {
      const user = setupUser()
      render(<ControlledExpressionEditor schema={workflowContextSchema} debounceMs={0} previewFn={acceptAnything} />)

      await user.type(await findExpressionField(), '${{no')
      await user.click(await screen.findByTestId('expression-autocomplete-item-now'))
      await user.keyboard('.')

      expect(expressionText(await findExpressionField())).toBe('${now.')
      expect(await screen.findByTestId('expression-autocomplete-item-hour')).toBeInTheDocument()
    })
  })

  describe('Live preview', () => {
    it('shows the result value and type on a successful preview', async () => {
      const previewFn = vi.fn<[string, string], Promise<PreviewOutcome>>(async () => ({
        ok: true,
        value: 2,
        type: 'Number',
      }))

      render(
        <ExpressionEditor
          value="1+1"
          onChange={vi.fn()}
          debounceMs={0}
          previewFn={previewFn}
        />,
      )

      await waitFor(() => {
        const preview = screen.getByTestId('expression-preview')
        expect(preview.textContent).toMatch(/2/)
        expect(preview.textContent).toMatch(/Number/)
      })
    })

    it('shows a Json result as its JSON text, not a type name', async () => {
      const previewFn = vi.fn<[string, string], Promise<PreviewOutcome>>(async () => ({
        ok: true,
        value: { rooms: ['Kuchnia'], on: true },
        type: 'Json',
      }))

      render(<ExpressionEditor value="${previous.n.obj}" onChange={vi.fn()} debounceMs={0} previewFn={previewFn} />)

      await waitFor(() => {
        expect(screen.getByTestId('expression-preview').textContent).toContain('evaluates to: {"rooms":["Kuchnia"],"on":true} (Json)')
      })
    })

    it('calls the preview function with the expression body and scope', async () => {
      const previewFn = vi.fn<[string, string], Promise<PreviewOutcome>>(async () => ({
        ok: true,
        value: 2,
        type: 'Number',
      }))

      render(
        <ExpressionEditor
          value="1+1"
          onChange={vi.fn()}
          contextScope="workflow:abc"
          debounceMs={0}
          previewFn={previewFn}
        />,
      )

      await waitFor(() => {
        expect(previewFn).toHaveBeenCalledWith('1+1', 'workflow:abc')
      })
    })

    it('does not call preview for empty input', async () => {
      const previewFn = vi.fn<[string, string], Promise<PreviewOutcome>>(async () => ({
        ok: true,
        value: null,
        type: 'Null',
      }))

      render(
        <ExpressionEditor
          value=""
          onChange={vi.fn()}
          debounceMs={0}
          previewFn={previewFn}
        />,
      )

      await flushPending()

      expect(previewFn).not.toHaveBeenCalled()
    })
  })

  describe('Error preview', () => {
    it('shows the error message when the preview call returns ok=false', async () => {
      const previewFn = vi.fn<[string, string], Promise<PreviewOutcome>>(async () => ({
        ok: false,
        error: {
          message: 'unexpected end of input',
          position: 3,
        },
      }))

      render(
        <ExpressionEditor
          value="1 +"
          onChange={vi.fn()}
          debounceMs={0}
          previewFn={previewFn}
        />,
      )

      await waitFor(() => {
        const preview = screen.getByTestId('expression-preview')
        expect(preview.textContent).toMatch(/error/i)
        expect(preview.textContent).toMatch(/unexpected end of input/i)
      })
    })

    it('includes the error position in the preview output', async () => {
      const previewFn = vi.fn<[string, string], Promise<PreviewOutcome>>(async () => ({
        ok: false,
        error: {
          message: 'unexpected end of input',
          position: 3,
        },
      }))

      render(
        <ExpressionEditor
          value="1 +"
          onChange={vi.fn()}
          debounceMs={0}
          previewFn={previewFn}
        />,
      )

      await waitFor(() => {
        const preview = screen.getByTestId('expression-preview')
        expect(preview.textContent).toMatch(/position 3/i)
      })
    })
  })
})
