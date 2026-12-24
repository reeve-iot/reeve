import { screen, fireEvent, waitFor } from '@testing-library/react'
import { useState } from 'react'
import { describe, expect, it } from 'vitest'
import { createMemoryRouter, RouterProvider, Link } from 'react-router-dom'
import { render as rtlRender } from '@testing-library/react'
import { useUnsavedChanges } from './useUnsavedChanges.tsx'

function EditorPage({ isDirty }: { isDirty: boolean }) {
  const { confirmDialog } = useUnsavedChanges(isDirty, { context: 'test editor' })
  return (
    <div>
      <p>{isDirty ? 'dirty' : 'clean'}</p>
      <Link to="/other">Go to other page</Link>
      {confirmDialog}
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
  it('keeps the open dialog, and the click on it, when the editor renders again', async () => {
    function BusyEditorPage() {
      const [renders, setRenders] = useState(0)
      return (
        <>
          <button type="button" onClick={() => setRenders((count) => count + 1)}>rendered {renders}</button>
          <EditorPage isDirty />
        </>
      )
    }
    const router = createMemoryRouter(
      [{ path: '/', element: <BusyEditorPage /> }, { path: '/other', element: <OtherPage /> }],
      { initialEntries: ['/'] },
    )
    rtlRender(<RouterProvider router={router} />)
    fireEvent.click(screen.getByText('Go to other page'))
    const stay = await screen.findByRole('button', { name: /stay/i })

    fireEvent.click(screen.getByText('rendered 0'))

    expect(screen.getByText('rendered 1')).toBeInTheDocument()
    expect(stay).toBeInTheDocument()
  })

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
