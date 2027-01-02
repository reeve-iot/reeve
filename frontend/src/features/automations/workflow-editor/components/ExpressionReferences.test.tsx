import { describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { useState } from 'react'
import { render } from '../../../../test/render'
import { setupUser } from '../../../../test/userEvent'
import { expressionText, findExpressionField, selectExpressionText } from '../../../../test/expressionField'
import { ExpressionEditor, type ExpressionAutocompleteNode, type PreviewOutcome } from './ExpressionEditor'

const HELPER = 'a'.repeat(32)
const GONE = 'f'.repeat(32)

const schema = (name: string): ExpressionAutocompleteNode[] => [
  { name: 'helper', type: 'namespace', children: [{ name: HELPER, reference: HELPER, label: name, type: 'Boolean' }] },
  { name: 'now', type: 'DateTime', children: [] },
]

const succeed = async (): Promise<PreviewOutcome> => ({ ok: true, value: true, type: 'Boolean' })

function Host({ initial, onChange, disabled, previewFn = succeed }: {
  initial: string
  onChange?: (next: string) => void
  disabled?: boolean
  previewFn?: () => Promise<PreviewOutcome>
}) {
  const [value, setValue] = useState(initial)
  const [name, setName] = useState('Hall → armed')
  return (
    <>
      <button type="button" onClick={() => { setName('Porch → armed') }}>rename</button>
      <ExpressionEditor
        value={value}
        onChange={(next) => { setValue(next); onChange?.(next) }}
        schema={schema(name)}
        disabled={disabled}
        previewFn={previewFn}
        debounceMs={0}
      />
    </>
  )
}

describe('references in the expression field', () => {
  it('follows a rename without changing or reporting the text', async () => {
    const user = setupUser()
    const onChange = vi.fn()
    render(<Host initial={`\${helper.${HELPER}}`} onChange={onChange} />)
    const field = await findExpressionField()
    expect(field).toHaveTextContent('${helper.Hall → armed}')

    await user.click(screen.getByRole('button', { name: 'rename' }))

    await waitFor(() => expect(field).toHaveTextContent('${helper.Porch → armed}'))
    expect(expressionText(field)).toBe(`\${helper.${HELPER}}`)
    expect(onChange).not.toHaveBeenCalled()
  })

  it('deletes a whole id with one Backspace, as the cursor cannot enter it', async () => {
    const user = setupUser()
    render(<Host initial={`\${helper.${HELPER}}`} />)
    const field = await findExpressionField()
    await user.click(field)
    selectExpressionText(field, `\${helper.${HELPER}`.length)

    await user.keyboard('{Backspace}')

    expect(expressionText(field)).toBe('${helper.}')
  })

  it('leaves a name typed by hand as typed', async () => {
    render(<Host initial="${helper.armed}" />)

    expect(await findExpressionField()).toHaveTextContent('${helper.armed}')
  })

  it('names the ids in a refusal of the preview', async () => {
    render(<Host initial="1" previewFn={async () => ({
      ok: false,
      error: { message: `\${helper.${HELPER}} is not a number; \${helper.${GONE}} is unknown` },
    })} />)

    await waitFor(() => expect(screen.getByTestId('expression-preview'))
      .toHaveTextContent('Hall → armed is not a number; a helper that no longer exists or that you cannot view is unknown'))
  })

  it.each([
    ['inside an id, which marks its name', `\${helper.${HELPER}} > 1`, '${helper.'.length + 5, 'Hall → armed'],
    ['at the start of an id', `\${helper.${HELPER}} > 1`, '${helper.'.length, 'Hall → armed'],
    ['after an id, where the shown text is shorter', `\${helper.${HELPER}} > 1`, `\${helper.${HELPER}} `.length, '>'],
    ['at the end of the text', '1 +', 3, '\u00a0'],
  ])('marks the place of a preview error %s', async (_case, body, position, marked) => {
    render(<Host initial={body} previewFn={async () => ({ ok: false, error: { message: 'Refused', position } })} />)
    const field = await findExpressionField()

    await waitFor(() => expect(field.querySelector('.cm-problem')?.textContent).toBe(marked))
    const said = marked === '\u00a0' ? 'the end of the text' : marked
    expect(screen.getByTestId('expression-preview').textContent).toBe(`error: Refused at ${said}`)
  })

  it('drops the mark once the text is no longer the one that was refused', async () => {
    const user = setupUser()
    render(<Host initial="1 +" previewFn={vi.fn()
      .mockResolvedValueOnce({ ok: false, error: { message: 'Refused', position: 0 } })
      .mockReturnValue(new Promise(() => {}))} />)
    const field = await findExpressionField()
    await waitFor(() => expect(field.querySelector('.cm-problem')).not.toBeNull())

    await user.type(field, '2')

    await waitFor(() => expect(field.querySelector('.cm-problem')).toBeNull())
  })

  it('takes no input while disabled', async () => {
    render(<Host initial="1 + 1" disabled />)

    const field = await findExpressionField()
    expect(field).toHaveAttribute('contenteditable', 'false')
    expect(field).toHaveAttribute('aria-disabled', 'true')
  })
})
