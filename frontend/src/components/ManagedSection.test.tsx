import { screen } from '@testing-library/react'
import FormControlLabel from '@mui/material/FormControlLabel'
import { useState } from 'react'
import { describe, expect, it } from 'vitest'
import { render } from '../test/render'
import { setupUser } from '../test/userEvent'
import { ManagedCheckbox, ManagedSection, ManagedSwitch, ManagedTextField } from './ManagedSection'

function Form({ managed }: { managed: boolean }) {
  const [issuer, setIssuer] = useState('https://auth.example')
  const [scope, setScope] = useState('openid')
  const [enabled, setEnabled] = useState(true)
  const [synced, setSynced] = useState(false)
  return (
    <ManagedSection managed={managed}>
      <ManagedTextField label="Issuer" value={issuer} onChange={(event) => setIssuer(event.target.value)} />
      <ManagedTextField
        label="Scope"
        value={scope}
        onChange={(event) => setScope(event.target.value)}
        slotProps={{ input: () => ({ 'aria-describedby': 'scope-help' }) }}
      />
      <FormControlLabel
        label="Enabled"
        control={<ManagedCheckbox checked={enabled} disabled={false} onChange={(event) => setEnabled(event.target.checked)} />}
      />
      <FormControlLabel
        label="Sync"
        control={<ManagedSwitch checked={synced} onChange={(event) => setSynced(event.target.checked)} />}
      />
    </ManagedSection>
  )
}

describe('ManagedSection', () => {
  it('keeps every value on show but refuses typing and toggling while the feature is managed', async () => {
    render(<Form managed />)
    const user = setupUser({ pointerEventsCheck: 0 })

    await user.type(screen.getByLabelText('Issuer'), '/x')
    await user.type(screen.getByLabelText('Scope'), ' email')
    await user.click(screen.getByLabelText('Enabled'))
    await user.click(screen.getByLabelText('Sync'))

    expect(screen.getByLabelText('Issuer')).toHaveValue('https://auth.example')
    expect(screen.getByLabelText('Scope')).toHaveValue('openid')
    expect(screen.getByLabelText('Scope')).toHaveAttribute('aria-describedby', 'scope-help')
    expect(screen.getByLabelText('Enabled')).toBeChecked()
    expect(screen.getByLabelText('Enabled')).toBeDisabled()
    expect(screen.getByLabelText('Sync')).not.toBeChecked()
    expect(screen.getByLabelText('Sync')).toBeDisabled()
  })

  it('leaves the controls editable when the feature is kept in the database', async () => {
    render(<Form managed={false} />)
    const user = setupUser()

    await user.type(screen.getByLabelText('Issuer'), '/x')
    await user.type(screen.getByLabelText('Scope'), ' email')
    await user.click(screen.getByLabelText('Enabled'))
    await user.click(screen.getByLabelText('Sync'))

    expect(screen.getByLabelText('Issuer')).toHaveValue('https://auth.example/x')
    expect(screen.getByLabelText('Scope')).toHaveValue('openid email')
    expect(screen.getByLabelText('Enabled')).not.toBeChecked()
    expect(screen.getByLabelText('Sync')).toBeChecked()
  })
})
