import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { useState, type ComponentType, type ReactElement } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { render as renderApp } from '../../test/render'
import { DecimalGuardHost } from '../../test/decimalGuardHost'
import { CameraMotionTriggerForm } from './CameraMotionTriggerForm'
import { CameraObjectDetectedTriggerForm } from './CameraObjectDetectedTriggerForm'
import { CameraPlateRecognizedTriggerForm } from './CameraPlateRecognizedTriggerForm'
import { CameraSoundDetectedTriggerForm } from './CameraSoundDetectedTriggerForm'
import { CronTriggerForm } from './CronTriggerForm'
import { DeviceEventTriggerForm } from './DeviceEventTriggerForm'
import { GeofenceTriggerForm } from './GeofenceTriggerForm'
import { StateChangeTriggerForm } from './StateChangeTriggerForm'
import { SunTriggerForm } from './SunTriggerForm'

const render = (ui: ReactElement) => renderApp(<DecimalGuardHost>{ui}</DecimalGuardHost>)

type FormProps = { configurationJson: string; onChange: (json: string) => void }

function Parent({ Form, emitted }: { Form: ComponentType<FormProps>; emitted: (json: string) => void }) {
  const [renders, setRenders] = useState(0)
  return (
    <>
      <button onClick={() => setRenders(renders + 1)}>Re-render</button>
      <Form configurationJson="{}" onChange={(json) => emitted(json)} />
    </>
  )
}

describe('trigger forms', () => {
  it.each([
    ['motion', CameraMotionTriggerForm],
    ['object detected', CameraObjectDetectedTriggerForm],
    ['plate recognized', CameraPlateRecognizedTriggerForm],
    ['sound detected', CameraSoundDetectedTriggerForm],
    ['cron', CronTriggerForm],
    ['device event', DeviceEventTriggerForm],
    ['geofence', GeofenceTriggerForm],
    ['state change', StateChangeTriggerForm],
    ['sun', SunTriggerForm],
  ])('%s emits when the operator edits, not when the parent re-renders', async (_name, Form) => {
    const emitted = vi.fn()
    const user = setupUser()

    render(<Parent Form={Form} emitted={emitted} />)
    expect(emitted).toHaveBeenCalledTimes(1)

    await user.click(screen.getByRole('button', { name: 'Re-render' }))
    await user.click(screen.getByRole('button', { name: 'Re-render' }))

    expect(emitted).toHaveBeenCalledTimes(1)
  })

  it('sends the next edit to the newest onChange', async () => {
    const first = vi.fn()
    const second = vi.fn()
    const user = setupUser()
    function Swapping() {
      const [swapped, setSwapped] = useState(false)
      return (
        <>
          <button onClick={() => setSwapped(true)}>Swap</button>
          <SunTriggerForm configurationJson="{}" onChange={swapped ? second : first} />
        </>
      )
    }

    render(<Swapping />)
    await user.click(screen.getByRole('button', { name: 'Swap' }))
    await user.type(screen.getByLabelText('Offset (minutes)'), '5')

    expect(first).toHaveBeenCalledTimes(1)
    expect(second).toHaveBeenCalledWith(expect.stringContaining('5'))
  })
})
