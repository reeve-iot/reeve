import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, screen } from '@testing-library/react'
import { render } from '../../../../test/render'
import { buildUser } from '../../../../test/fixtures'
import { useAuthStore } from '../../../auth/authStore'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { BlockPalette } from './BlockPalette'

const scriptBlockType = {
  blockTypeId: 'CSharpScript',
  displayName: 'C# Script',
  description: 'Executes custom C# code.',
  category: 'Scripting',
  inputs: [],
  outputs: [],
  hasDynamicPorts: true,
  configurationSchema: [],
  subCanvasNames: [],
  subCanvasInputs: {},
  subCanvasOutputs: {},
}

const requestQuickAddBlock = vi.fn()

function signIn(cSharpScripting: boolean | undefined) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['workflows.scripting'], ['Administrator'], { matterBridge: true, managedFeatures: [], cSharpScripting }),
  })
}

function openScriptingCategory() {
  render(<BlockPalette />)
  fireEvent.click(screen.getByTestId('palette-category-Scripting'))
  return screen.getByTestId('workflow-block-CSharpScript')
}

describe('BlockPalette — C# scripting switched off by the deployment', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    seedWorkflowEditorStore({
      blockTypes: [scriptBlockType],
      nodes: [],
      edges: [],
      selectedNodeId: null,
      workflowInputParams: [],
      isPaletteDragActive: false,
      canvasStack: [],
      setPaletteDragActive: vi.fn(),
      requestQuickAddBlock,
    })
  })

  it('refuses the block even to a user who holds the scripting permission', () => {
    signIn(false)
    const entry = openScriptingCategory()

    expect(entry).toHaveAttribute('draggable', 'false')
    fireEvent.click(entry)
    expect(requestQuickAddBlock).not.toHaveBeenCalled()
  })

  it('offers the block when the deployment leaves scripting on or says nothing', () => {
    signIn(true)
    const entry = openScriptingCategory()

    expect(entry).toHaveAttribute('draggable', 'true')
    fireEvent.click(entry)
    expect(requestQuickAddBlock).toHaveBeenCalledWith('CSharpScript')
  })

  it('treats an absent flag as scripting available', () => {
    signIn(undefined)
    const entry = openScriptingCategory()

    expect(entry).toHaveAttribute('draggable', 'true')
  })
})
