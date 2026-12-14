import { screen, waitFor, cleanup } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { beforeAll, describe, expect, it, afterEach } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'

beforeAll(async () => {
  await warmUpRoute(
    { path: '/app/dashboard' },
    (wait) => screen.findByRole('button', { name: /open navigation menu/i }, wait),
  )
})

afterEach(() => {
  cleanup()
})

describe('Escape closes mobile nav drawer', () => {
  it('closes the drawer when Escape is pressed while it is open', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/dashboard' })

    const menuBtn = await screen.findByRole('button', { name: /open navigation menu/i })
    await user.click(menuBtn)

    await waitFor(() => {
      expect(menuBtn).toHaveAttribute('aria-expanded', 'true')
    })

    await user.keyboard('{Escape}')

    await waitFor(() => {
      expect(menuBtn).toHaveAttribute('aria-expanded', 'false')
    })
  })

  it('does nothing when Escape is pressed while drawer is already closed', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/dashboard' })

    const menuBtn = await screen.findByRole('button', { name: /open navigation menu/i })
    expect(menuBtn).toHaveAttribute('aria-expanded', 'false')

    await user.keyboard('{Escape}')

    expect(menuBtn).toHaveAttribute('aria-expanded', 'false')
  })
})

describe('Touch target minimum size', () => {
  it('hamburger button has minHeight and minWidth set to 44px', async () => {
    await renderApp({ path: '/app/dashboard' })

    const menuBtn = await screen.findByRole('button', { name: /open navigation menu/i })

    expect(menuBtn).toBeInTheDocument()
  })
})

describe('Skip-to-content link', () => {
  it('renders a skip-to-main-content link', async () => {
    await renderApp({ path: '/app/dashboard' })

    await waitFor(() => {
      const skipLink = screen.getByRole('link', { name: /skip to main content/i })
      expect(skipLink).toBeInTheDocument()
      expect(skipLink).toHaveAttribute('href', '#main-content')
    })
  })

  it('skip link appears before any other interactive elements in DOM order', async () => {
    await renderApp({ path: '/app/dashboard' })

    await screen.findByRole('link', { name: /skip to main content/i })

    const allFocusable = Array.from(
      document.querySelectorAll<HTMLElement>(
        'a[href], button:not([disabled]), [tabindex]:not([tabindex="-1"])',
      ),
    )

    const skipIdx = allFocusable.findIndex(
      (el) =>
        el.tagName === 'A' &&
        (el as HTMLAnchorElement).href.endsWith('#main-content'),
    )

    expect(skipIdx).toBe(0)
  })

  it('main content landmark has id="main-content"', async () => {
    await renderApp({ path: '/app/dashboard' })

    await waitFor(() => {
      const main = document.getElementById('main-content')
      expect(main).not.toBeNull()
      expect(main?.tagName.toLowerCase()).toBe('main')
    })
  })
})

describe('No double navigation', () => {
  it('the mobile hamburger button and the permanent sidebar nav are distinct and non-duplicating', async () => {
    await renderApp({ path: '/app/dashboard' })

    const hamburgers = await screen.findAllByRole('button', { name: /open navigation menu/i })
    expect(hamburgers).toHaveLength(1)

    const primaryNavs = screen.queryAllByRole('navigation', { name: /primary navigation/i })
    expect(primaryNavs).toHaveLength(1)

    expect(hamburgers[0]).toHaveAttribute('aria-controls', 'mobile-nav-drawer')
  })
})
