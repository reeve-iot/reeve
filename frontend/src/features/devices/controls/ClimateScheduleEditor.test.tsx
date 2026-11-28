import { render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { ClimateScheduleEditor } from './ClimateScheduleEditor'
import {
  parseScheduleString,
  serializeScheduleSlots,
  type ScheduleSlot,
} from './climateScheduleUtils'

describe('parseScheduleString', () => {
  it('parses a valid schedule string into slots', () => {
    const result = parseScheduleString('06:00/20°C 08:30/22°C 11:30/18°C 12:30/21°C 17:30/23°C 22:00/16°C')
    expect(result).toHaveLength(6)
    expect(result[0]).toEqual({ hour: 6, minute: 0, temperature: 20 })
    expect(result[1]).toEqual({ hour: 8, minute: 30, temperature: 22 })
    expect(result[5]).toEqual({ hour: 22, minute: 0, temperature: 16 })
  })

  it('parses fractional temperatures', () => {
    const result = parseScheduleString('06:00/20.5°C 08:00/21.5°C')
    expect(result[0].temperature).toBe(20.5)
    expect(result[1].temperature).toBe(21.5)
  })

  it('returns empty array for empty string', () => {
    expect(parseScheduleString('')).toHaveLength(0)
    expect(parseScheduleString('   ')).toHaveLength(0)
  })
})

describe('serializeScheduleSlots', () => {
  it('serializes slots to schedule string format', () => {
    const slots: ScheduleSlot[] = [
      { hour: 6, minute: 0, temperature: 20 },
      { hour: 8, minute: 30, temperature: 22 },
    ]
    expect(serializeScheduleSlots(slots)).toBe('06:00/20°C 08:30/22°C')
  })

  it('pads hours and minutes with leading zeros', () => {
    const slots: ScheduleSlot[] = [{ hour: 6, minute: 5, temperature: 18 }]
    expect(serializeScheduleSlots(slots)).toBe('06:05/18°C')
  })
})

describe('parse → serialize roundtrip', () => {
  it('roundtrips a full schedule string without data loss', () => {
    const original = '06:00/20°C 08:00/16°C 11:30/18°C 12:30/21°C 17:30/23°C 22:00/15°C'
    const parsed = parseScheduleString(original)
    const serialized = serializeScheduleSlots(parsed)
    expect(serialized).toBe(original)
  })

  it('roundtrips fractional temperatures', () => {
    const original = '06:00/20.5°C 08:00/16.5°C 11:30/18°C 12:30/21°C 17:30/23°C 22:00/15°C'
    const parsed = parseScheduleString(original)
    const serialized = serializeScheduleSlots(parsed)
    expect(serialized).toBe(original)
  })
})

describe('ClimateScheduleEditor rendering', () => {
  const defaultSlots: ScheduleSlot[] = [
    { hour: 6, minute: 0, temperature: 20 },
    { hour: 8, minute: 0, temperature: 22 },
    { hour: 11, minute: 30, temperature: 18 },
    { hour: 12, minute: 30, temperature: 21 },
    { hour: 17, minute: 30, temperature: 23 },
    { hour: 22, minute: 0, temperature: 16 },
  ]

  async function expandSchedule(user: ReturnType<typeof setupUser>, label: string) {
    await user.click(screen.getByRole('button', { name: new RegExp(`^${label} schedule$`, 'i') }))
  }

  it('keeps the schedule collapsed by default (no slot rows in the accessibility tree until expanded)', () => {
    render(
      <ClimateScheduleEditor
        label="Workdays"
        slots={defaultSlots}
        onChange={vi.fn()}
        minTemp={5}
        maxTemp={30}
      />,
    )
    expect(screen.queryAllByRole('slider')).toHaveLength(0)
    expect(screen.getByRole('button', { name: /^workdays schedule$/i })).toHaveAttribute('aria-expanded', 'false')
  })

  it('renders 6 slot rows with time and temperature inputs once expanded', async () => {
    const user = setupUser()
    render(
      <ClimateScheduleEditor
        label="Workdays"
        slots={defaultSlots}
        onChange={vi.fn()}
        minTemp={5}
        maxTemp={30}
      />,
    )

    await expandSchedule(user, 'Workdays')

    const timeInputs = document.querySelectorAll('input[type="time"]')
    expect(timeInputs).toHaveLength(6)

    const sliders = screen.getAllByRole('slider')
    expect(sliders).toHaveLength(6)
  })

  it('renders the label', () => {
    render(
      <ClimateScheduleEditor
        label="Holidays"
        slots={defaultSlots}
        onChange={vi.fn()}
        minTemp={5}
        maxTemp={30}
      />,
    )

    expect(screen.getByText('Holidays')).toBeInTheDocument()
  })

  it('calls onChange with updated slots when temperature changes', async () => {
    const user = setupUser()
    const handleChange = vi.fn()

    render(
      <ClimateScheduleEditor
        label="Workdays"
        slots={defaultSlots}
        onChange={handleChange}
        minTemp={5}
        maxTemp={30}
      />,
    )

    await expandSchedule(user, 'Workdays')

    const firstSlider = screen.getAllByRole('slider')[0]
    firstSlider.focus()
    await user.keyboard('{ArrowRight}')

    expect(handleChange).toHaveBeenCalled()
    const updatedSlots: ScheduleSlot[] = handleChange.mock.calls[handleChange.mock.calls.length - 1][0]
    expect(updatedSlots).toHaveLength(6)
    expect(updatedSlots[0].temperature).toBeGreaterThan(defaultSlots[0].temperature)
  })

  it('disables all inputs when disabled prop is true', async () => {
    const user = setupUser()
    render(
      <ClimateScheduleEditor
        label="Workdays"
        slots={defaultSlots}
        onChange={vi.fn()}
        disabled
        minTemp={5}
        maxTemp={30}
      />,
    )

    await expandSchedule(user, 'Workdays')

    const timeInputs = document.querySelectorAll('input[type="time"]')
    timeInputs.forEach((input) => expect(input).toBeDisabled())

    const sliders = screen.getAllByRole('slider')
    sliders.forEach((slider) => expect(slider).toBeDisabled())
  })

  it('renders default slots when slots array is empty', () => {
    render(
      <ClimateScheduleEditor
        label="Workdays"
        slots={[]}
        onChange={vi.fn()}
        minTemp={1}
        maxTemp={30}
      />,
    )

    const timeInputs = document.querySelectorAll('input[type="time"]')
    expect(timeInputs).toHaveLength(6)
  })

  it('has reset button that calls onChange with default slot times', async () => {
    const user = setupUser()
    const handleChange = vi.fn()

    render(
      <ClimateScheduleEditor
        label="Workdays"
        slots={defaultSlots}
        onChange={handleChange}
        minTemp={5}
        maxTemp={30}
      />,
    )

    await user.click(screen.getByRole('button', { name: /reset workdays schedule/i }))

    expect(handleChange).toHaveBeenCalledOnce()
    const resetSlots: ScheduleSlot[] = handleChange.mock.calls[0][0]
    expect(resetSlots).toHaveLength(6)
    expect(resetSlots[0]).toMatchObject({ hour: 6, minute: 0 })
    expect(resetSlots[5]).toMatchObject({ hour: 22, minute: 0 })
  })
})
