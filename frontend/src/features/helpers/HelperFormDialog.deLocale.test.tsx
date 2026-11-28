import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { stubBrowserLocale } from '../../test/browserLocale'
import { HelperFormDialog } from './HelperFormDialog'

stubBrowserLocale('de-DE')

describe('HelperFormDialog number fields in a browser that groups with "."', () => {
  it('refuses a typed "1.500" bound instead of creating a helper bounded at 1.5', async () => {
    const user = setupUser()
    const onSubmitCreate = vi.fn()
    render(
      <HelperFormDialog
        open
        mode="create"
        isPending={false}
        onClose={() => {}}
        onSubmitCreate={onSubmitCreate}
        onSubmitUpdate={() => {}}
      />,
    )
    await user.type(screen.getByRole('textbox', { name: /^name/i }), 'rate')
    await user.type(screen.getByRole('textbox', { name: /display name/i }), 'Rate')
    await user.click(screen.getByRole('combobox', { name: /type/i }))
    await user.click(await screen.findByRole('option', { name: /^number/i }))

    const max = screen.getByRole('textbox', { name: 'Max' })
    await user.type(max, '1.500')

    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    const create = screen.getByRole('button', { name: /^create/i })
    await waitFor(() => expect(create).toBeDisabled())

    await user.clear(max)
    await user.type(max, '1,5')
    await waitFor(() => expect(create).toBeEnabled())
    await user.click(create)
    expect(JSON.parse(onSubmitCreate.mock.calls[0][0].configJson)).toEqual({ max: 1.5 })
  })
})
