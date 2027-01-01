import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/apiErrors'
import { queryClient } from '../../../lib/queryClient'
import { settleQueries } from '../../../test/settle'
import type { Helper } from '../../../contracts/helperContracts'
import { render } from '../../../test/render'
import { buildUser, testIds, typedDeviceDetailsFixture } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { HelperBooleanWidget } from './HelperBooleanWidget'
import { HelperNumberWidget } from './HelperNumberWidget'
import { HelperCounterWidget } from './HelperCounterWidget'
import type {
  HelperBooleanWidget as HelperBooleanWidgetType,
  HelperNumberWidget as HelperNumberWidgetType,
  HelperCounterWidget as HelperCounterWidgetType,
} from '../types'

const NOW = '2026-05-21T10:00:00Z'
const HELPER_ID = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

function makeBoolHelper(value = 'false'): Helper {
  return {
    id: HELPER_ID,
    type: 'Boolean',
    name: 'vacation_mode',
    displayName: 'Vacation Mode',
    valueJson: value,
    configJson: '{}',
    attachedToLogicalDeviceId: null,
    createdAtUtc: NOW,
    updatedAtUtc: NOW,
  }
}

function makeNumberHelper(value = '21.5', configJson = '{"min":10,"max":30}'): Helper {
  return {
    id: HELPER_ID,
    type: 'Number',
    name: 'thermostat',
    displayName: 'Thermostat',
    valueJson: value,
    configJson,
    attachedToLogicalDeviceId: null,
    createdAtUtc: NOW,
    updatedAtUtc: NOW,
  }
}

function makeCounterHelper(value = '5', configJson = '{"min":0,"max":100,"defaultIncrement":1}'): Helper {
  return {
    id: HELPER_ID,
    type: 'Counter',
    name: 'button_presses',
    displayName: 'Button Presses',
    valueJson: value,
    configJson,
    attachedToLogicalDeviceId: null,
    createdAtUtc: NOW,
    updatedAtUtc: NOW,
  }
}

const boolWidget: HelperBooleanWidgetType = {
  type: 'helperBoolean',
  helperId: HELPER_ID,
}

const numberWidget: HelperNumberWidgetType = {
  type: 'helperNumber',
  helperId: HELPER_ID,
}

const counterWidget: HelperCounterWidgetType = {
  type: 'helperCounter',
  helperId: HELPER_ID,
}

beforeEach(() => {
  useAuthStore.setState({ user: buildUser(), status: 'authenticated' })
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('HelperBooleanWidget', () => {
  it('renders the helper name and current value (false = off)', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeBoolHelper('false')])

    render(<HelperBooleanWidget widget={boolWidget} />)

    expect(await screen.findByText('vacation_mode')).toBeInTheDocument()
    const toggle = screen.getByRole('switch') as HTMLInputElement
    expect(toggle.checked).toBe(false)
  })

  it('renders with value true = checked', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeBoolHelper('true')])

    render(<HelperBooleanWidget widget={boolWidget} />)

    const toggle = await screen.findByRole('switch') as HTMLInputElement
    expect(toggle.checked).toBe(true)
  })

  it('shows warning when helperId is empty', () => {
    render(<HelperBooleanWidget widget={{ type: 'helperBoolean', helperId: '' }} />)

    expect(screen.getByText(/Helper not configured/i)).toBeInTheDocument()
  })

  it('calls setValue with correct valueJson when toggle is flipped', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeBoolHelper('false')])
    const setValueSpy = vi.spyOn(apiClient.helpers, 'setValue').mockResolvedValue(makeBoolHelper('true'))

    render(<HelperBooleanWidget widget={boolWidget} />)

    const switchEl = await screen.findByTestId('helper-bool-switch-vacation_mode')
    await user.click(switchEl)

    await waitFor(() => {
      expect(setValueSpy).toHaveBeenCalledWith(
        HELPER_ID,
        expect.objectContaining({ valueJson: 'true' }),
      )
    })
  })

  it('calls setValue with false when toggle is flipped from on to off', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeBoolHelper('true')])
    const setValueSpy = vi.spyOn(apiClient.helpers, 'setValue').mockResolvedValue(makeBoolHelper('false'))

    render(<HelperBooleanWidget widget={boolWidget} />)

    const switchEl = await screen.findByTestId('helper-bool-switch-vacation_mode')
    await user.click(switchEl)

    await waitFor(() => {
      expect(setValueSpy).toHaveBeenCalledWith(
        HELPER_ID,
        expect.objectContaining({ valueJson: 'false' }),
      )
    })
  })
})

describe('HelperNumberWidget', () => {
  it('renders the display name and current value', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeNumberHelper('21.5')])

    render(<HelperNumberWidget widget={numberWidget} />)

    expect(await screen.findByText('Thermostat')).toBeInTheDocument()
    expect(screen.getAllByText('21.5').length).toBeGreaterThan(0)
  })

  it('shows slider when min/max are configured', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeNumberHelper('21.5', '{"min":10,"max":30}')])

    render(<HelperNumberWidget widget={numberWidget} />)

    await screen.findByText('Thermostat')
    const slider = screen.getByTestId('helper-number-slider-thermostat')
    expect(slider).toBeInTheDocument()
  })

  it('shows text input when no min/max configured', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeNumberHelper('21.5', '{}')])

    render(<HelperNumberWidget widget={numberWidget} />)

    await screen.findByText('Thermostat')
    const input = screen.getByTestId('helper-number-input-thermostat')
    expect(input).toBeInTheDocument()
  })

  it('shows warning when helperId is empty', () => {
    render(<HelperNumberWidget widget={{ type: 'helperNumber', helperId: '' }} />)

    expect(screen.getByText(/Helper not configured/i)).toBeInTheDocument()
  })

  it('calls setValue when text input value changes and blurs', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeNumberHelper('21.5', '{}')])
    const setValueSpy = vi.spyOn(apiClient.helpers, 'setValue').mockResolvedValue(makeNumberHelper('25'))

    render(<HelperNumberWidget widget={numberWidget} />)

    const wrapper = await screen.findByTestId('helper-number-input-thermostat')
    const input = wrapper.querySelector('input') as HTMLInputElement
    expect(input).toBeTruthy()

    await user.clear(input)
    await user.type(input, '25')
    await user.tab()

    await waitFor(() => {
      expect(setValueSpy).toHaveBeenCalledWith(
        HELPER_ID,
        expect.objectContaining({ valueJson: '25' }),
      )
    })
  })
})

describe('HelperCounterWidget', () => {
  it('renders the display name and current value', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeCounterHelper('5')])

    render(<HelperCounterWidget widget={counterWidget} />)

    expect(await screen.findByText('Button Presses')).toBeInTheDocument()
    expect(screen.getByTestId('helper-counter-value-button_presses')).toHaveTextContent('5')
  })

  it('shows increment and decrement buttons', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeCounterHelper('5')])

    render(<HelperCounterWidget widget={counterWidget} />)

    await screen.findByText('Button Presses')
    expect(screen.getByTestId('helper-counter-inc-button_presses')).toBeInTheDocument()
    expect(screen.getByTestId('helper-counter-dec-button_presses')).toBeInTheDocument()
  })

  it('shows warning when helperId is empty', () => {
    render(<HelperCounterWidget widget={{ type: 'helperCounter', helperId: '' }} />)

    expect(screen.getByText(/Helper not configured/i)).toBeInTheDocument()
  })

  it('calls increment with +step when + button is clicked', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeCounterHelper('5')])
    const incrementSpy = vi.spyOn(apiClient.helpers, 'increment').mockResolvedValue(makeCounterHelper('6'))

    render(<HelperCounterWidget widget={counterWidget} />)

    const incButton = await screen.findByTestId('helper-counter-inc-button_presses')
    await user.click(incButton)

    await waitFor(() => {
      expect(incrementSpy).toHaveBeenCalledWith(
        HELPER_ID,
        expect.objectContaining({ delta: 1 }),
      )
    })
  })

  it('calls increment with -step when - button is clicked', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeCounterHelper('5')])
    const incrementSpy = vi.spyOn(apiClient.helpers, 'increment').mockResolvedValue(makeCounterHelper('4'))

    render(<HelperCounterWidget widget={counterWidget} />)

    const decButton = await screen.findByTestId('helper-counter-dec-button_presses')
    await user.click(decButton)

    await waitFor(() => {
      expect(incrementSpy).toHaveBeenCalledWith(
        HELPER_ID,
        expect.objectContaining({ delta: -1 }),
      )
    })
  })

  it('uses defaultIncrement from config as step', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeCounterHelper('0', '{"min":0,"max":100,"defaultIncrement":5}')])
    const incrementSpy = vi.spyOn(apiClient.helpers, 'increment').mockResolvedValue(makeCounterHelper('5'))

    render(<HelperCounterWidget widget={counterWidget} />)

    const incButton = await screen.findByTestId('helper-counter-inc-button_presses')
    await user.click(incButton)

    await waitFor(() => {
      expect(incrementSpy).toHaveBeenCalledWith(
        HELPER_ID,
        expect.objectContaining({ delta: 5 }),
      )
    })
  })
})

describe('helper widgets on a failed read', () => {
  it('keeps a load failure apart from a removal', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockRejectedValue(new ApiError('Server error', 500))
    render(<HelperCounterWidget widget={counterWidget} />)

    expect(await screen.findByText('Helper could not be loaded')).toBeInTheDocument()
    expect(screen.queryByText('Helper removed')).not.toBeInTheDocument()
  })
})

describe('helper widgets for a dashboard viewer without device control', () => {
  beforeEach(() => {
    useAuthStore.setState({ user: buildUser(['dashboards.view'], ['Read-only Viewer']), status: 'authenticated' })
  })

  it('shows a boolean helper without a toggle the server would refuse', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeBoolHelper('true')])

    render(<HelperBooleanWidget widget={boolWidget} />)

    const toggle = await screen.findByRole('switch') as HTMLInputElement
    expect(toggle.checked).toBe(true)
    expect(toggle).toBeDisabled()
  })

  it('shows a counter without increment buttons the server would refuse', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeCounterHelper('5')])

    render(<HelperCounterWidget widget={counterWidget} />)

    expect(await screen.findByTestId('helper-counter-value-button_presses')).toHaveTextContent('5')
    expect(screen.getByTestId('helper-counter-inc-button_presses')).toBeDisabled()
    expect(screen.getByTestId('helper-counter-dec-button_presses')).toBeDisabled()
  })

  it('shows a number helper without an input the server would refuse', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeNumberHelper('21.5', '{}')])

    render(<HelperNumberWidget widget={numberWidget} />)

    expect(await screen.findByText('Thermostat')).toBeInTheDocument()
    expect(screen.getByRole('textbox')).toBeDisabled()
  })

  it('offers the controls once the user can control devices', async () => {
    useAuthStore.setState({ user: buildUser(['dashboards.view', 'devices.control'], ['Family Member']), status: 'authenticated' })
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeBoolHelper('false')])

    render(<HelperBooleanWidget widget={boolWidget} />)

    expect(await screen.findByRole('switch')).toBeEnabled()
  })
})

describe('helper widgets on a helper attached to a device', () => {
  beforeEach(() => {
    useAuthStore.setState({ user: buildUser(['dashboards.view', 'devices.control'], ['Family Member']), status: 'authenticated' })
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockImplementation(async (deviceIds) => deviceIds.map((id) => typedDeviceDetailsFixture[id]))
  })

  it.each([
    ['a device the user may only view', testIds.logicalHallSensor, false],
    ['a device the user can control', testIds.logicalKitchenLight, true],
  ])('offers the counter buttons on %s only when the user can control it', async (_case, deviceId, enabled) => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([{ ...makeCounterHelper('5'), attachedToLogicalDeviceId: deviceId }])

    render(<HelperCounterWidget widget={counterWidget} />)

    const increment = await screen.findByTestId('helper-counter-inc-button_presses')
    await waitFor(() => expect(apiClient.devices.getTypedDevicesBulk).toHaveBeenCalled())
    if (enabled) {
      await waitFor(() => expect(increment).toBeEnabled())
    } else {
      await waitFor(() => expect(screen.getByTestId('helper-counter-value-button_presses')).toHaveTextContent('5'))
      expect(increment).toBeDisabled()
      expect(screen.getByTestId('helper-counter-dec-button_presses')).toBeDisabled()
    }
  })

  it('offers the toggle on a view-only device to a user who manages helpers', async () => {
    useAuthStore.setState({ user: buildUser(['dashboards.view', 'helpers.manage'], ['Admin']), status: 'authenticated' })
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([{ ...makeBoolHelper('false'), attachedToLogicalDeviceId: testIds.logicalHallSensor }])

    render(<HelperBooleanWidget widget={boolWidget} />)

    expect(await screen.findByRole('switch')).toBeEnabled()
    expect(apiClient.devices.getTypedDevicesBulk).not.toHaveBeenCalled()
  })
})

function serve(helper: Helper) {
  vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([helper])
}

function held() {
  let reject!: (error: Error) => void
  const promise = new Promise<Helper>((_resolve, onReject) => {
    reject = onReject
  })
  return { promise, reject }
}

const notifications = vi.fn()

describe('helper widgets while reading', () => {
  it.each([
    ['boolean', <HelperBooleanWidget widget={boolWidget} />],
    ['number', <HelperNumberWidget widget={numberWidget} />],
    ['counter', <HelperCounterWidget widget={counterWidget} />],
  ])('spins and then says the %s helper could not be loaded', async (_name, widget) => {
    vi.spyOn(apiClient.helpers, 'list').mockRejectedValue(new ApiError('Server error', 500))

    render(widget)

    expect(screen.getByRole('progressbar')).toBeInTheDocument()
    expect(await screen.findByText('Helper could not be loaded')).toBeInTheDocument()
  })
})

describe('helper widgets while a value is written', () => {
  beforeEach(() => window.addEventListener('reeve:notification', notifications))
  afterEach(() => {
    window.removeEventListener('reeve:notification', notifications)
    notifications.mockReset()
  })

  it('shows the switch flipped and locked, and puts it back with the reason when the write fails', async () => {
    serve(makeBoolHelper('false'))
    const write = held()
    vi.spyOn(apiClient.helpers, 'setValue').mockReturnValue(write.promise)
    render(<HelperBooleanWidget widget={boolWidget} />)
    const toggle = await screen.findByRole('switch')

    await setupUser().click(toggle)

    await waitFor(() => expect(toggle).toBeChecked())
    expect(toggle).toBeDisabled()

    write.reject(new Error('Refused by the server'))

    expect(await screen.findByRole('alert')).toHaveTextContent('Refused by the server')
    await waitFor(() => expect(toggle).not.toBeChecked())
    expect(toggle).toBeEnabled()
    expect(notifications).not.toHaveBeenCalled()
  })

  it('counts at once, locks both buttons, and puts the count back with the reason', async () => {
    serve(makeCounterHelper('5'))
    const write = held()
    vi.spyOn(apiClient.helpers, 'increment').mockReturnValue(write.promise)
    render(<HelperCounterWidget widget={counterWidget} />)
    const increment = await screen.findByTestId('helper-counter-inc-button_presses')
    const value = screen.getByTestId('helper-counter-value-button_presses')

    await setupUser().click(increment)

    await waitFor(() => expect(value).toHaveTextContent('6'))
    expect(increment).toBeDisabled()
    expect(screen.getByTestId('helper-counter-dec-button_presses')).toBeDisabled()

    write.reject(new Error('Refused by the server'))

    expect(await screen.findByRole('alert')).toHaveTextContent('Refused by the server')
    await waitFor(() => expect(value).toHaveTextContent('5'))
    expect(notifications).not.toHaveBeenCalled()
  })

  it('shows the typed number at once, locks the field, and puts the number back with the reason', async () => {
    serve(makeNumberHelper('21.5', '{"unit":"°C"}'))
    const write = held()
    const setValue = vi.spyOn(apiClient.helpers, 'setValue').mockReturnValue(write.promise)
    render(<HelperNumberWidget widget={numberWidget} />)
    const input = (await screen.findByTestId('helper-number-input-thermostat')).querySelector('input') as HTMLInputElement
    expect(screen.getByText('°C')).toBeInTheDocument()
    const user = setupUser()

    await user.clear(input)
    await user.type(input, '25{Enter}')

    expect(await screen.findByRole('heading', { level: 6 })).toHaveTextContent('25°C')
    expect(input).toBeDisabled()
    expect(setValue).toHaveBeenCalledWith(HELPER_ID, { valueJson: '25' })

    write.reject(new Error('Refused by the server'))

    expect(await screen.findByRole('alert')).toHaveTextContent('Refused by the server')
    await waitFor(() => expect(screen.getByRole('heading', { level: 6 })).toHaveTextContent('21.5°C'))
    expect(input).toHaveValue('21.5')
    expect(notifications).not.toHaveBeenCalled()
  })

  it.each([
    ['Enter', '25{Enter}'],
    ['blur', '25{Tab}'],
  ])('writes a typed number exactly once on %s', async (_name, keys) => {
    serve(makeNumberHelper('21.5', '{}'))
    const setValue = vi.spyOn(apiClient.helpers, 'setValue').mockResolvedValue(makeNumberHelper('25', '{}'))
    render(<HelperNumberWidget widget={numberWidget} />)
    const input = (await screen.findByTestId('helper-number-input-thermostat')).querySelector('input') as HTMLInputElement
    const user = setupUser()

    await user.clear(input)
    await user.type(input, keys)
    await settleQueries(queryClient)

    expect(setValue).toHaveBeenCalledTimes(1)
    expect(setValue).toHaveBeenCalledWith(HELPER_ID, { valueJson: '25' })
  })

  it('writes nothing on Enter when the number was not changed', async () => {
    serve(makeNumberHelper('21.5', '{}'))
    const setValue = vi.spyOn(apiClient.helpers, 'setValue')
    render(<HelperNumberWidget widget={numberWidget} />)
    const input = (await screen.findByTestId('helper-number-input-thermostat')).querySelector('input') as HTMLInputElement

    await setupUser().type(input, '{Enter}')
    await settleQueries(queryClient)

    expect(setValue).not.toHaveBeenCalled()
  })

  it('does not write a number that was not changed', async () => {
    serve(makeNumberHelper('21.5', '{}'))
    const setValue = vi.spyOn(apiClient.helpers, 'setValue')
    render(<HelperNumberWidget widget={numberWidget} />)
    const input = (await screen.findByTestId('helper-number-input-thermostat')).querySelector('input') as HTMLInputElement
    const user = setupUser()

    await user.click(input)
    await user.tab()

    expect(setValue).not.toHaveBeenCalled()
  })

  it('writes the number a slider is moved to', async () => {
    serve(makeNumberHelper('21', '{"min":10,"max":30,"step":1}'))
    const setValue = vi.spyOn(apiClient.helpers, 'setValue').mockResolvedValue(makeNumberHelper('22'))
    render(<HelperNumberWidget widget={numberWidget} />)
    const slider = await screen.findByRole('slider')

    slider.focus()
    await setupUser().keyboard('{ArrowRight}')

    await waitFor(() => expect(setValue).toHaveBeenCalledWith(HELPER_ID, { valueJson: '22' }))
  })

  it('shows a dash for a number that is none, and zero for a count that is none', async () => {
    serve(makeNumberHelper('unknown', '{}'))
    const { unmount } = render(<HelperNumberWidget widget={numberWidget} />)
    expect(await screen.findByRole('heading', { level: 6 })).toHaveTextContent('—')
    unmount()
    queryClient.clear()
    vi.restoreAllMocks()

    serve(makeCounterHelper('unknown'))
    render(<HelperCounterWidget widget={counterWidget} />)
    expect(await screen.findByTestId('helper-counter-value-button_presses')).toHaveTextContent('0')
  })
})
