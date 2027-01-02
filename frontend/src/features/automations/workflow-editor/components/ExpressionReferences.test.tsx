import { describe, expect, it, vi } from 'vitest'
import { fireEvent, screen, waitFor } from '@testing-library/react'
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

const KITCHEN = '1'.repeat(32)
const LAMP = '2'.repeat(32)
const ARMED = '3'.repeat(32)
const AWAY = '4'.repeat(32)

const device = (name: string, reference: string, label = name) =>
  ({ name, reference, label, type: 'namespace', children: [] })

const helperNodes: ExpressionAutocompleteNode = {
  name: 'helper',
  type: 'namespace',
  children: [
    { name: 'away', reference: AWAY, label: 'away', type: 'Boolean' },
    { name: ARMED, reference: ARMED, label: 'Kitchen → armed', type: 'Boolean' },
  ],
}

const devices = [
  device('Kitchen', KITCHEN),
  device('Kitchen lamp', LAMP),
  device('5'.repeat(32), '5'.repeat(32), 'Twin (Hall)'),
  device('6'.repeat(32), '6'.repeat(32), 'Twin (Attic)'),
]

const home: ExpressionAutocompleteNode[] = [
  { name: 'device', type: 'namespace', children: devices },
  { name: 'deviceRaw', type: 'namespace', children: devices },
  helperNodes,
]

function Typed({ initial = '', onChange, schema: known = home }: {
  initial?: string
  onChange?: (next: string) => void
  schema?: ExpressionAutocompleteNode[]
}) {
  const [value, setValue] = useState(initial)
  return (
    <>
      <ExpressionEditor value={value} onChange={(next) => { setValue(next); onChange?.(next) }} schema={known} previewFn={succeed} debounceMs={0} />
      <button type="button">elsewhere</button>
    </>
  )
}

async function field() {
  const user = setupUser()
  const element = await findExpressionField()
  await user.click(element)
  return { user, element }
}

const typing = (text: string) => text.replaceAll('{', '{{').replaceAll('[', '[[')

describe('a name typed by hand', () => {
  it.each([
    ['a standalone helper', '${helper.away}', `\${helper.${AWAY}}`],
    ['a helper of a device', '${helper.Kitchen.armed}', `\${helper.${ARMED}}`],
    ['a helper of a device given by id', `\${helper.${KITCHEN}.armed}`, `\${helper.${ARMED}}`],
    ['a device', '${device.Kitchen.sensor.temperature} > 1', `\${device.${KITCHEN}.sensor.temperature} > 1`],
    ['raw data of a device', 'jsonPath(${deviceRaw.Kitchen}, "$.a", "Int")', `jsonPath(\${deviceRaw.${KITCHEN}}, "$.a", "Int")`],
  ])('becomes the id of %s once the reference is left', async (_case, typed, stored) => {
    const onChange = vi.fn()
    render(<Typed onChange={onChange} />)
    const { user, element } = await field()

    await user.type(element, typing(typed))

    expect(expressionText(element)).toBe(stored)
    expect(onChange).toHaveBeenLastCalledWith(stored)
  })

  it('stays as typed until the brace closes it, so a longer name can still follow', async () => {
    render(<Typed />)
    const { user, element } = await field()

    await user.type(element, typing('${device.Kitchen'))
    expect(expressionText(element)).toBe('${device.Kitchen')
    await user.keyboard(' lamp}')

    expect(expressionText(element)).toBe(`\${device.${LAMP}}`)
  })

  it('waits while the cursor is inside the braces, and converts when it moves out', async () => {
    render(<Typed />)
    const { user, element } = await field()
    await user.type(element, typing('${helper.}'))
    selectExpressionText(element, '${helper.'.length)
    await user.paste('away')
    expect(expressionText(element)).toBe('${helper.away}')

    selectExpressionText(element, '${helper.away}'.length)

    expect(expressionText(element)).toBe(`\${helper.${AWAY}}`)
  })

  it('is converted when the field loses the focus with the cursor still inside', async () => {
    render(<Typed />)
    const { user, element } = await field()
    await user.type(element, typing('${helper.}'))
    selectExpressionText(element, '${helper.'.length)
    await user.paste('away')

    await user.click(screen.getByRole('button', { name: 'elsewhere' }))

    await waitFor(() => expect(expressionText(element)).toBe(`\${helper.${AWAY}}`))
  })

  it.each([
    ['a name no object has', '${device.Cellar}'],
    ['a name two devices share', '${device.Twin}'],
    ['a helper the device does not have', '${helper.Kitchen.away}'],
    ['a reference inside a string', '"${helper.away}"'],
    ['a string with an escaped quote', '"\\" ${helper.away}"'],
  ])('stays as typed for %s', async (_case, text) => {
    render(<Typed />)
    const { user, element } = await field()

    await user.type(element, typing(text))
    await user.click(screen.getByRole('button', { name: 'elsewhere' }))

    expect(expressionText(element)).toBe(text)
  })

  it('converts a helper of a device where the schema lists no devices, as in a workflow', async () => {
    render(<Typed schema={[helperNodes]} />)
    const { user, element } = await field()

    await user.type(element, typing('${helper.Kitchen.armed} && ${device.Kitchen}'))

    expect(expressionText(element)).toBe(`\${helper.${ARMED}} && \${device.Kitchen}`)
  })

  it('converts pasted text', async () => {
    render(<Typed />)
    const { user, element } = await field()

    await user.paste('${helper.away} && ${device.Kitchen.contact.open}')

    expect(expressionText(element)).toBe(`\${helper.${AWAY}} && \${device.${KITCHEN}.contact.open}`)
  })

  it('comes back with undo and is not converted again at once', async () => {
    render(<Typed />)
    const { user, element } = await field()
    await user.paste('${helper.away}')

    fireEvent.keyDown(element, { key: 'z', code: 'KeyZ', ctrlKey: true })
    await user.click(screen.getByRole('button', { name: 'elsewhere' }))

    expect(expressionText(element)).toBe('${helper.away}')
  })

  it('is left alone in a stored expression that is only looked at', async () => {
    const onChange = vi.fn()
    render(<Typed initial="${helper.away} > 1" onChange={onChange} />)
    const { user, element } = await field()
    selectExpressionText(element, 0)

    await user.click(screen.getByRole('button', { name: 'elsewhere' }))

    expect(expressionText(element)).toBe('${helper.away} > 1')
    expect(onChange).not.toHaveBeenCalled()
  })
})
