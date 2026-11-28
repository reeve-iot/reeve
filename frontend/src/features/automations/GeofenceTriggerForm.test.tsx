import { act, screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import { buildUser, geofencesFixture, triggerTypesFixture, workflowsFixture, automationFoldersFixture } from '../../test/fixtures'
import { render } from '../../test/render'

const counter = vi.hoisted(() => ({ emits: 0 }))

vi.mock('./GeofenceTriggerForm', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./GeofenceTriggerForm')>()
  const Wrapped = (props: Parameters<typeof actual.GeofenceTriggerForm>[0]) =>
    actual.GeofenceTriggerForm({ ...props, onChange: (json: string) => { counter.emits += 1; props.onChange(json) } })
  return { ...actual, GeofenceTriggerForm: Wrapped }
})

const { AutomationForm } = await import('./AutomationForm')

describe('geofence trigger form in AutomationForm', () => {
  afterEach(() => vi.useRealTimers())

  it('does not keep emitting while the operator is idle', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)
    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(screen.getAllByRole('combobox')[2])
    await user.click(await screen.findByRole('option', { name: 'Geofence Enter Trigger' }))

    vi.useFakeTimers({ toFake: ['setTimeout', 'setInterval'] })
    await act(async () => { await vi.advanceTimersByTimeAsync(300) })
    const before = counter.emits
    await act(async () => { await vi.advanceTimersByTimeAsync(1000) })

    expect(counter.emits - before).toBe(0)
  })
})
