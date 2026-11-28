import { createElement } from 'react'
import HomeIcon from '@mui/icons-material/Home'
import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'

import { render } from '../../test/render'
import { BasicBottomNav } from './BasicBottomNav'
import type { NavigationItem } from './pluginNav'

const items: NavigationItem[] = [
  { to: '/app', label: 'Start', icon: createElement(HomeIcon), exact: true },
  { to: '/app/scenes', label: 'Scenes', icon: createElement(HomeIcon) },
]

describe('BasicBottomNav', () => {
  it('marks the current place and links to the others', () => {
    render(<BasicBottomNav items={items} isActive={(item) => item.to === '/app/scenes'} onMore={() => {}} moreExpanded={false} />)

    expect(screen.getByRole('link', { name: 'Scenes' })).toHaveAttribute('aria-current', 'page')
    expect(screen.getByRole('link', { name: 'Start' })).not.toHaveAttribute('aria-current')
    expect(screen.getByRole('link', { name: 'Start' })).toHaveAttribute('href', '/app')
  })

  it('opens the full navigation from More', async () => {
    const onMore = vi.fn()
    render(<BasicBottomNav items={items} isActive={() => false} onMore={onMore} moreExpanded={false} />)

    await setupUser().click(screen.getByRole('button', { name: 'More' }))

    expect(onMore).toHaveBeenCalledTimes(1)
  })
})
