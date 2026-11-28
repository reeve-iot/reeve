import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../test/render'
import { CapabilitySwitchedOffNotice } from './CapabilitySwitchedOffNotice'

describe('CapabilitySwitchedOffNotice', () => {
  it('says the deployment switched this off and where to change it', () => {
    render(<CapabilitySwitchedOffNotice />)

    expect(screen.getByText(/switched off by the deployment/i)).toBeInTheDocument()
    expect(screen.getByText(/change it in the deployment configuration and restart/i)).toBeInTheDocument()
  })
})
