import { describe, expect, it, vi } from 'vitest'
import { fireEvent, screen, waitFor } from '@testing-library/react'
import { render } from '../../../../test/render'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { setupUser } from '../../../../test/userEvent'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { BlockPalette } from './BlockPalette'

const block = (id: string) => screen.queryByTestId(`workflow-block-${id}`)

function open() {
  seedWorkflowEditorStore({ blockTypes: SEEDED_BLOCK_TYPES })
  render(<BlockPalette />)
  return setupUser()
}

describe('BlockPalette', () => {
  it('opens the groups with a match during a search, and puts them back afterwards', async () => {
    const user = open()
    await user.click(screen.getByTestId('palette-category-Scenes'))
    expect(block('ActivateScene')).toBeInTheDocument()
    expect(block('SetProperty')).not.toBeInTheDocument()

    await user.type(screen.getByLabelText('Search blocks'), 'property')
    expect(block('SetProperty')).toBeInTheDocument()
    expect(screen.queryByTestId('palette-category-Scenes')).not.toBeInTheDocument()

    await user.clear(screen.getByLabelText('Search blocks'))
    expect(block('ActivateScene')).toBeInTheDocument()
    await waitFor(() => expect(block('SetProperty')).not.toBeInTheDocument())
  })

  it('says when no block matches', async () => {
    const user = open()

    await user.type(screen.getByLabelText('Search blocks'), 'zzz')

    expect(screen.getByText('No block matches this search.')).toBeInTheDocument()
  })

  it('asks for the clicked block to be added', async () => {
    const user = open()
    await user.type(screen.getByLabelText('Search blocks'), 'set property')

    await user.click(screen.getByTestId('workflow-block-SetProperty'))

    expect(useWorkflowEditorStore.getState().quickAddBlockTypeId).toBe('SetProperty')
  })

  it('drags the block under the type the canvas reads', async () => {
    const user = open()
    await user.type(screen.getByLabelText('Search blocks'), 'set property')
    const dataTransfer = { setData: vi.fn(), effectAllowed: 'none' }

    fireEvent.dragStart(screen.getByTestId('workflow-block-SetProperty'), { dataTransfer })
    expect(dataTransfer.setData).toHaveBeenCalledWith('application/reeve-workflow-block', 'SetProperty')
    expect(useWorkflowEditorStore.getState().isPaletteDragActive).toBe(true)

    fireEvent.dragEnd(screen.getByTestId('workflow-block-SetProperty'))
    expect(useWorkflowEditorStore.getState().isPaletteDragActive).toBe(false)
  })
})
