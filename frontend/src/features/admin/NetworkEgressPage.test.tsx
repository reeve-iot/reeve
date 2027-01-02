import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { NetworkEgressPage } from './NetworkEgressPage'
import { parseAllowlistPatterns } from './networkEgressUtils'
import { changesFrom } from '../../test/changes'

function signIn(permissions: string[]) {
  useAuthStore.setState({ user: buildUser(permissions), status: 'authenticated' })
}

describe('NetworkEgressPage — gate + allowlist', () => {
  it('hides the controls when the user lacks egress.view', () => {
    signIn(['devices.view'])
    render(<NetworkEgressPage />)
    expect(screen.getByText(/network egress is restricted/i)).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: /allowlist/i })).not.toBeInTheDocument()
  })

  it('adds a single allowlist entry', async () => {
    const user = setupUser()
    signIn(['egress.view', 'egress.manage'])
    render(<NetworkEgressPage />)

    await user.click(await screen.findByRole('button', { name: /add entries/i }))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/patterns/i), 'api.new.example')
    await changesFrom()('Egress')
    await user.click(within(dialog).getByRole('button', { name: 'Add' }))

    expect(await screen.findByText('api.new.example')).toBeInTheDocument()
  }, 15000)

  it('adds many allowlist entries from a multiline input', async () => {
    const user = setupUser()
    signIn(['egress.view', 'egress.manage'])
    render(<NetworkEgressPage />)

    await user.click(await screen.findByRole('button', { name: /add entries/i }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByLabelText(/patterns/i))
    await user.paste('one.example.com\ntwo.example.com\nthree.example.com')
    await changesFrom()('Egress')
    await user.click(within(dialog).getByRole('button', { name: 'Add' }))

    expect(await screen.findByText('one.example.com')).toBeInTheDocument()
    expect(await screen.findByText('two.example.com')).toBeInTheDocument()
    expect(await screen.findByText('three.example.com')).toBeInTheDocument()
  }, 15000)

  it('deletes a db entry after confirmation but offers no delete for config entries', async () => {
    const user = setupUser()
    signIn(['egress.view', 'egress.manage'])
    render(<NetworkEgressPage />)

    expect(await screen.findByText('api.weather.example')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /delete api\.weather\.example/i })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /delete hooks\.example\.com/i }))
    const dialog = await screen.findByRole('dialog')
    await changesFrom()('Egress')
    await user.click(within(dialog).getByRole('button', { name: 'Delete' }))

    await waitFor(() => expect(screen.queryByText('hooks.example.com')).not.toBeInTheDocument())
  }, 15000)

  it('edits the note on a db entry (PATCH note field)', async () => {
    const user = setupUser()
    signIn(['egress.view', 'egress.manage'])
    render(<NetworkEgressPage />)

    const row = (await screen.findByText('hooks.example.com')).closest('tr') as HTMLElement
    await user.click(within(row).getByRole('button', { name: /edit note for hooks\.example\.com/i }))

    const dialog = await screen.findByRole('dialog')
    const noteField = within(dialog).getByLabelText('Note')
    await user.clear(noteField)
    await user.type(noteField, 'reviewed 2026-07')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('reviewed 2026-07')).toBeInTheDocument()
    await changesFrom()('Egress')
    await waitFor(() => expect(screen.queryByText('webhook target')).not.toBeInTheDocument())
  }, 15000)

  it('surfaces an inline error when toggling an entry fails (no silent swallow)', async () => {
    const user = setupUser()
    signIn(['egress.view', 'egress.manage'])
    server.use(
      http.patch('/api/admin/egress/allowlist/:id', () =>
        HttpResponse.json(
          { title: 'Toggle failed', detail: 'Could not update entry.', status: 500 },
          { status: 500 },
        ),
      ),
    )
    render(<NetworkEgressPage />)

    const row = (await screen.findByText('hooks.example.com')).closest('tr') as HTMLElement
    await user.click(within(row).getByRole('switch'))

    expect(await screen.findByText(/could not update entry/i)).toBeInTheDocument()
  }, 15000)

  it('keeps the delete dialog open and shows an error when delete fails', async () => {
    const user = setupUser()
    signIn(['egress.view', 'egress.manage'])
    server.use(
      http.delete('/api/admin/egress/allowlist/:id', () =>
        HttpResponse.json(
          { title: 'Delete failed', detail: 'Could not delete entry.', status: 500 },
          { status: 500 },
        ),
      ),
    )
    render(<NetworkEgressPage />)

    await user.click(await screen.findByRole('button', { name: /delete hooks\.example\.com/i }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: 'Delete' }))

    expect(await screen.findByText(/could not delete entry/i)).toBeInTheDocument()
    expect(screen.getByRole('dialog')).toBeInTheDocument()
  }, 15000)
})

describe('parseAllowlistPatterns', () => {
  it('splits on whitespace/newlines/commas, trims, drops blanks, and de-dupes', () => {
    expect(
      parseAllowlistPatterns('a.example.com, b.example.com\n a.example.com  c.example.com\n\n , b.example.com'),
    ).toEqual(['a.example.com', 'b.example.com', 'c.example.com'])
  })
})
