import { waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { expect } from 'vitest'

export function setupUser(options?: Parameters<typeof userEvent.setup>[0]) {
  return userEvent.setup({ delay: null, ...options })
}

export function findEnabled(find: () => HTMLElement): Promise<HTMLElement> {
  return waitFor(() => {
    const element = find()
    expect(element).not.toHaveAttribute('aria-disabled', 'true')
    expect(element).toBeEnabled()
    return element
  })
}
