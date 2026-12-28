import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor, fireEvent } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'

vi.mock('./CSharpCodeEditor', () => ({
  default: ({
    value,
    onChange,
    ariaLabel,
  }: {
    value: string
    onChange: (next: string) => void
    ariaLabel?: string
  }) => (
    <textarea
      data-testid="csharp-code-editor"
      aria-label={ariaLabel ?? 'C# code editor'}
      value={value}
      onChange={(e) => onChange(e.target.value)}
    />
  ),
}))

const mockUpdateNodeConfig = vi.fn()
const mockPatchNodeConfig = vi.fn()
const mockUpdateNodePassthrough = vi.fn()

function makeStoreWithCodeField(codeValue = '') {
  return {
    selectedNodeId: 'node1',
    nodes: [
      {
        id: 'node1',
        blockTypeId: 'csharp-script-block',
        configuration: { Code: codeValue },
        passthrough: [],
        position: { x: 0, y: 0 },
      },
    ],
    edges: [],
    blockTypes: [
      {
        blockTypeId: 'csharp-script-block',
        displayName: 'C# Script',
        description: 'Execute C# code',
        category: 'scripting',
        inputs: [],
        outputs: [],
        hasDynamicPorts: false,
        configurationSchema: [
          {
            name: 'Code',
            label: 'Script',
            type: 'Code',
            required: true,
            description: 'C# code to execute',
            defaultValue: '',
          },
        ],
        subCanvasNames: [],
        subCanvasInputs: {},
        subCanvasOutputs: {},
      },
    ],
    workflowInputParams: [],
    updateNodeConfig: mockUpdateNodeConfig,
    patchNodeConfig: mockPatchNodeConfig,
    updateNodePassthrough: mockUpdateNodePassthrough,
    isPaletteDragActive: false,
    canvasStack: [],
  }
}

describe('CSharpCodeEditor integration in NodeConfigPanel', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    seedWorkflowEditorStore(
      makeStoreWithCodeField('return 42;'),
    )
  })

  it('renders the code editor stub for a Code-type config field', async () => {
    render(<NodeConfigPanel />)
    expect(await screen.findByTestId('csharp-code-editor')).toBeInTheDocument()
  })

  it('displays the current Code value in the editor', async () => {
    render(<NodeConfigPanel />)
    const editor = await screen.findByTestId('csharp-code-editor')
    expect(editor).toHaveValue('return 42;')
  })

  it('patches the node config with the new code value when the editor changes', async () => {
    render(<NodeConfigPanel />)
    const editor = await screen.findByTestId('csharp-code-editor')

    fireEvent.change(editor, { target: { value: 'return 99;' } })

    await waitFor(() => {
      expect(mockPatchNodeConfig).toHaveBeenCalledWith('node1', { Code: 'return 99;' })
    })
  })

  it('shows the field description as helper text', () => {
    render(<NodeConfigPanel />)
    expect(screen.getByText('C# code to execute')).toBeInTheDocument()
  })

  it('renders an Expand button', () => {
    render(<NodeConfigPanel />)
    expect(
      screen.getByRole('button', { name: /expand c# code editor/i }),
    ).toBeInTheDocument()
  })

  it.each([
    ['Sum the meters', 'Sum the meters — C# script'],
    [undefined, 'C# Script — C# script'],
  ])('titles the expanded editor of a block named %s', async (displayName, title) => {
    const state = makeStoreWithCodeField()
    seedWorkflowEditorStore({ ...state, nodes: state.nodes.map((node) => ({ ...node, displayName })) })
    const user = setupUser()
    render(<NodeConfigPanel />)

    await user.click(screen.getByRole('button', { name: /expand c# code editor/i }))

    expect(await screen.findByText(title)).toBeInTheDocument()
  })

  it('opens the editor dialog when the Expand button is clicked', async () => {
    const user = setupUser()
    render(<NodeConfigPanel />)

    await user.click(screen.getByRole('button', { name: /expand c# code editor/i }))

    expect(
      await screen.findByRole('textbox', { name: /c# script \(expanded\)/i }),
    ).toBeInTheDocument()
  })

  it('the dialog editor patches the node config when its value changes', async () => {
    const user = setupUser()
    render(<NodeConfigPanel />)

    await user.click(screen.getByRole('button', { name: /expand c# code editor/i }))

    const dialogEditor = await screen.findByRole('textbox', {
      name: /c# script \(expanded\)/i,
    })
    fireEvent.change(dialogEditor, { target: { value: 'var x = 1;' } })

    await waitFor(() => {
      expect(mockPatchNodeConfig).toHaveBeenCalledWith('node1', { Code: 'var x = 1;' })
    })
  })
})

describe('NodeConfigPanel — non-Code fields still render', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    seedWorkflowEditorStore(
      {
        selectedNodeId: 'node1',
        nodes: [
          {
            id: 'node1',
            blockTypeId: 'simple-block',
            configuration: { Delay: '5' },
            passthrough: [],
            position: { x: 0, y: 0 },
          },
        ],
        edges: [],
        blockTypes: [
          {
            blockTypeId: 'simple-block',
            displayName: 'Wait',
            description: 'Wait block',
            category: 'flow',
            inputs: [],
            outputs: [],
            hasDynamicPorts: false,
            configurationSchema: [
              {
                name: 'Delay',
                label: 'Delay (s)',
                type: 'Number',
                required: false,
                description: 'Seconds to wait',
                defaultValue: '1',
              },
            ],
            subCanvasNames: [],
            subCanvasInputs: {},
            subCanvasOutputs: {},
          },
        ],
        workflowInputParams: [],
        updateNodeConfig: mockUpdateNodeConfig,
        patchNodeConfig: mockPatchNodeConfig,
        updateNodePassthrough: mockUpdateNodePassthrough,
        isPaletteDragActive: false,
        canvasStack: [],
      },
    )

    server.use(
      http.get('/api/workflow-scripting-metadata', () =>
        HttpResponse.json({ globals: [], imports: [], referencedAssemblies: [], hostMembers: [] }),
      ),
    )
  })

  it('does not render the code editor for a Number field', () => {
    render(<NodeConfigPanel />)
    expect(screen.queryByTestId('csharp-code-editor')).not.toBeInTheDocument()
  })

  it('renders the PortValueEditor for the Number field instead', () => {
    render(<NodeConfigPanel />)
    expect(screen.getByText('Delay (s)')).toBeInTheDocument()
  })

  it('does not render the Expand button for a non-Code field', () => {
    render(<NodeConfigPanel />)
    expect(
      screen.queryByRole('button', { name: /expand c# code editor/i }),
    ).not.toBeInTheDocument()
  })
})
