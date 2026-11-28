import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import type { SceneSummaryResponse } from '../../contracts/generated/automations'
import { render } from '../../test/render'
import { SceneCard } from './SceneCard'

function scene(overrides: Partial<SceneSummaryResponse> = {}): SceneSummaryResponse {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    name: 'Movie night',
    description: null,
    icon: null,
    color: null,
    isEnabled: true,
    actionCount: 2,
    lastActivatedAtUtc: null,
    modelFindingCount: 0,
    modelWarningCount: 0,
    ...overrides,
  } as SceneSummaryResponse
}

function renderCard(s: SceneSummaryResponse, canManage = true) {
  render(<SceneCard scene={s} canManage={canManage} onActivate={() => {}} onEdit={() => {}} onDelete={() => {}} onToggleEnabled={() => {}} />)
}

describe('SceneCard', () => {
  it.each([
    [1, '1 action on a removed device'],
    [2, '2 actions on removed devices'],
  ])('says how many actions sit on removed devices (%i)', (count, text) => {
    renderCard(scene({ missingDeviceActionCount: count }))

    expect(screen.getByText(text)).toBeInTheDocument()
  })

  it('shows no removed-device pill on a whole scene', () => {
    renderCard(scene({ missingDeviceActionCount: 0 }))

    expect(screen.queryByText(/on (a )?removed devices?/)).not.toBeInTheDocument()
  })

  it.each([
    [1, '1 action'],
    [3, '3 actions'],
  ])('counts %i actions in agreement with the noun', (actionCount, text) => {
    renderCard(scene({ actionCount }))

    expect(screen.getByText(text)).toBeInTheDocument()
  })

  it('writes no filler where a scene has no description', () => {
    renderCard(scene({ description: null }))

    expect(screen.queryByText(/no description/i)).not.toBeInTheDocument()
  })

  it('shows the description when there is one', () => {
    renderCard(scene({ description: 'Dim the lights' }))

    expect(screen.getByText('Dim the lights')).toBeInTheDocument()
  })

  it('keeps run and preview but drops enable, edit and delete when the user cannot manage scenes', () => {
    renderCard(scene(), false)

    expect(screen.getByRole('button', { name: 'Activate Movie night' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Preview Movie night' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit Movie night' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Delete Movie night' })).not.toBeInTheDocument()
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it('says a scene is disabled to a user who cannot flip the switch', () => {
    renderCard(scene({ isEnabled: false }), false)

    expect(screen.getByText('Disabled')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Activate Movie night' })).toBeDisabled()
  })

  it('shows every control to a user who can manage scenes', () => {
    renderCard(scene(), true)

    expect(screen.getByRole('button', { name: 'Edit Movie night' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Delete Movie night' })).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: 'Disable scene Movie night' })).toBeInTheDocument()
  })
})
