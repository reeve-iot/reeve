import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { AutomationHoldNotice } from './AutomationHoldList'

const hold = (reason: 'device model' | 'workflow inputs changed' | 'device removed', detail: string | null = null) =>
  ({ reason, detail, placedAtUtc: '2026-05-01T00:00:00Z' })

describe('AutomationHoldNotice', () => {
  it('says each hold as a plain sentence with its cause and repair', () => {
    render(<AutomationHoldNotice isSwitchedOn holds={[hold('device removed', 'Kitchen lamp'), hold('workflow inputs changed')]} />)

    const [removed, inputs] = screen.getAllByRole('listitem')
    expect(removed).toHaveTextContent('On hold because a device it uses was removed.')
    expect(removed).toHaveTextContent('Kitchen lamp')
    expect(removed).toHaveTextContent('Point the automation and its workflow at a device that exists.')
    expect(inputs).toHaveTextContent("On hold because its workflow's inputs changed.")
    expect(inputs).toHaveTextContent("Save the automation with values that fit the workflow's inputs.")
    expect(screen.getByRole('status')).toHaveTextContent('It starts by itself once nothing holds it.')
  })

  it('says what to do about a reason this build does not know', () => {
    render(<AutomationHoldNotice isSwitchedOn holds={[{ reason: 'a later reason', detail: null, placedAtUtc: '2026-05-01T00:00:00Z' }]} />)

    const item = screen.getByRole('listitem')
    expect(item).toHaveTextContent('On hold because something it depends on changed.')
    expect(item).toHaveTextContent('Open the automation and check what it uses.')
  })

  it('does not promise a start to an automation that is switched off', () => {
    render(<AutomationHoldNotice isSwitchedOn={false} holds={[hold('device model')]} />)

    expect(screen.getByRole('status')).toHaveTextContent('It is switched off and stays off after the repair.')
  })

  it('says nothing for an automation without holds', () => {
    render(<AutomationHoldNotice isSwitchedOn holds={[]} />)

    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })
})
