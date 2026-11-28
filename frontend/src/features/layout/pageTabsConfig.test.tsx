import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { theme } from '../../lib/theme'
import { useAuthStore } from '../auth/authStore'
import { PageTabs } from './PageTabs'
import { MEDIA_PLANE_TABS } from './pageTabsConfig'

afterEach(cleanup)

beforeEach(() => {
  useAuthStore.setState({
    user: {
      id: '00000000-0000-0000-0000-0000000000aa',
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions: ['cameras.media.view'],
    },
    status: 'authenticated',
  })
})

function renderAt(pathname: string) {
  return render(
    <ThemeProvider theme={theme}>
      <MemoryRouter initialEntries={[pathname]}>
        <PageTabs tabs={MEDIA_PLANE_TABS} ariaLabel="Media plane sections" />
      </MemoryRouter>
    </ThemeProvider>,
  )
}

function selectedTabLabel(): string | null {
  const selected = screen.getAllByRole('tab').find((tab) => tab.getAttribute('aria-selected') === 'true')
  return selected?.textContent ?? null
}

describe('MEDIA_PLANE_TABS — the Overview prefix does not swallow its siblings', () => {
  it('selects Overview only on the Overview path', () => {
    renderAt('/app/admin/media-plane')
    expect(selectedTabLabel()).toBe('Overview')
  })

  it('selects Cameras on the Cameras path, not Overview', () => {
    renderAt('/app/admin/media-plane/cameras')
    expect(selectedTabLabel()).toBe('Cameras')
  })

  it('selects Transcoding on the Transcoding path, not Overview', () => {
    renderAt('/app/admin/media-plane/transcoding')
    expect(selectedTabLabel()).toBe('Transcoding')
  })

  it('hides every tab from a role without cameras.media.view', () => {
    useAuthStore.setState({ user: { ...useAuthStore.getState().user!, permissions: [] }, status: 'authenticated' })
    renderAt('/app/admin/media-plane')
    expect(screen.queryAllByRole('tab')).toHaveLength(0)
  })
})
