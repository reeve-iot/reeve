import { screen, fireEvent, waitFor } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { createMemoryRouter, RouterProvider, Link } from 'react-router-dom'
import { render as rtlRender } from '@testing-library/react'
import { useUnsavedChanges } from './useUnsavedChanges.tsx'

function EditorPage({ isDirty }: { isDirty: boolean }) {
  const { ConfirmDialog } = useUnsavedChanges(isDirty, { context: 'test editor' })
  return (
    <div>
      <p>{isDirty ? 'dirty' : 'clean'}</p>
      <Link to="/other">Go to other page</Link>
      <ConfirmDialog />
    </div>
  )
}

function OtherPage() {
  return <p>other page</p>
}

function renderApp(isDirty: boolean) {
  const router = createMemoryRouter(
    [
      { path: '/', element: <EditorPage isDirty={isDirty} /> },
      { path: '/other', element: <OtherPage /> },
    ],
    { initialEntries: ['/'] },
  )
  rtlRender(<RouterProvider router={router} />)
  return router
}

describe('useUnsavedChanges', () => {
  it('allows navigation without a dialog when not dirty', async () => {
    renderApp(false)
    fireEvent.click(screen.getByText('Go to other page'))
    await waitFor(() => expect(screen.getByText('other page')).toBeInTheDocument())
    expect(screen.queryByTestId('unsaved-changes-dialog')).not.toBeInTheDocument()
  })

  it('shows confirm dialog when navigating away with unsaved changes', async () => {
    renderApp(true)
    fireEvent.click(screen.getByText('Go to other page'))
    await waitFor(() =>
      expect(screen.getByTestId('unsaved-changes-dialog')).toBeInTheDocument(),
    )
    expect(screen.getByText('dirty')).toBeInTheDocument()
    expect(screen.queryByText('other page')).not.toBeInTheDocument()
  })

  it('cancels navigation when user clicks Stay', async () => {
    renderApp(true)
    fireEvent.click(screen.getByText('Go to other page'))
    await waitFor(() => screen.getByTestId('unsaved-changes-dialog'))
    fireEvent.click(screen.getByRole('button', { name: /stay/i }))
    await waitFor(() =>
      expect(screen.queryByTestId('unsaved-changes-dialog')).not.toBeInTheDocument(),
    )
    expect(screen.getByText('dirty')).toBeInTheDocument()
    expect(screen.queryByText('other page')).not.toBeInTheDocument()
  })

  it('allows navigation when user clicks Leave anyway', async () => {
    renderApp(true)
    fireEvent.click(screen.getByText('Go to other page'))
    await waitFor(() => screen.getByTestId('unsaved-changes-dialog'))
    fireEvent.click(screen.getByRole('button', { name: /leave anyway/i }))
    await waitFor(() => expect(screen.getByText('other page')).toBeInTheDocument())
    expect(screen.queryByTestId('unsaved-changes-dialog')).not.toBeInTheDocument()
  })
})
