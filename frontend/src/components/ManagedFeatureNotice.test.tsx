import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../test/render'
import { ManagedFeatureNotice } from './ManagedFeatureNotice'

describe('ManagedFeatureNotice', () => {
  it('says the setting comes from the deployment and cannot be edited here', () => {
    render(<ManagedFeatureNotice />)

    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.getByText(/cannot be edited here/i)).toBeInTheDocument()
  })
})
