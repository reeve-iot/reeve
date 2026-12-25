import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, fireEvent } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { DebugPanel } from './DebugPanel'
import type { DebugSessionResponse, DebugSnapshotResponse } from '../hooks/useWorkflowDebugSession'

const makeSession = (overrides: Partial<DebugSessionResponse> = {}): DebugSessionResponse => ({
  id: 'session-0001-0000-0000-000000000000',
  workflowId: 'wf-0001-0000-0000-000000000000',
  workflowExecutionLogId: null,
  ownerUserId: 'user-0001-0000-0000-000000000000',
  breakpointsJson: '[]',
  currentPauseNodeId: null,
  status: 'Running',
  createdAtUtc: '2026-05-25T10:00:00Z',
  lastActivityUtc: '2026-05-25T10:01:00Z',
  ...overrides,
})

const makeSnapshot = (nodeId: string, id = 'snap-0001'): DebugSnapshotResponse => ({
  id,
  debugSessionId: 'session-0001-0000-0000-000000000000',
  nodeId,
  capturedAtUtc: '2026-05-25T10:01:30Z',
  inputsJson: JSON.stringify({ param1: 'value1', param2: 42 }),
  outputsJson: null,
  variablesJson: JSON.stringify({ prevNode: { result: true } }),
  expressionEvalsJson: '{}',
})

const defaultProps = {
  open: true,
  onClose: vi.fn(),
  session: null,
  snapshots: [] as DebugSnapshotResponse[],
  latestSnapshot: null,
  isPaused: false,
  currentPauseNodeId: null,
  breakpoints: [] as string[],
  isConnected: false,
  labelNode: (nodeId: string) => `Block ${nodeId}`,
  describeProblem: (problem: { message: string }) => problem.message,
  onStep: vi.fn(),
  onStepInto: vi.fn(),
  onStepOver: vi.fn(),
  onResume: vi.fn(),
  onKill: vi.fn(),
}

describe('DebugPanel', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('shows why the server refused to start the run, with its diagnostics', () => {
    render(
      <DebugPanel
        {...defaultProps}
        startRefusal={{
          detail: 'The start was refused.',
          diagnostics: [{
            ruleId: 'start-argument-missing',
            message: "Parameter 'label' is required and no argument was supplied.",
            nodeId: null,
            portName: null,
            canvasPath: [],
            blockSource: null,
          }],
        }}
      />,
    )

    const refusal = screen.getByTestId('debug-start-refusal')
    expect(refusal).toHaveTextContent('The start was refused.')
    expect(refusal).toHaveTextContent("Parameter 'label' is required")
  })

  it('renders the Debugger header', () => {
    render(<DebugPanel {...defaultProps} />)
    expect(screen.getByText('Debugger')).toBeInTheDocument()
  })

  it('shows Disconnected chip when not connected', () => {
    render(<DebugPanel {...defaultProps} isConnected={false} />)
    expect(screen.getByText('Disconnected')).toBeInTheDocument()
  })

  it('shows Connected chip when connected', () => {
    render(<DebugPanel {...defaultProps} isConnected={true} />)
    expect(screen.getByText('Connected')).toBeInTheDocument()
  })

  it('shows session status chip when session is present', () => {
    const session = makeSession({ status: 'Paused' })
    render(<DebugPanel {...defaultProps} session={session} />)
    expect(screen.getByText('Paused')).toBeInTheDocument()
  })

  it('Step button is disabled when not paused', () => {
    render(<DebugPanel {...defaultProps} isPaused={false} />)
    expect(screen.getByTestId('debug-step-button')).toBeDisabled()
  })

  it('disables every command button while a command is unanswered', () => {
    render(<DebugPanel {...defaultProps} session={makeSession({ status: 'Paused' })} isPaused={true} commandPending />)

    for (const id of ['step', 'step-into', 'step-over', 'resume', 'kill']) {
      expect(screen.getByTestId(`debug-${id}-button`)).toBeDisabled()
    }
  })

  it('Step button is enabled when paused', () => {
    render(<DebugPanel {...defaultProps} isPaused={true} />)
    expect(screen.getByTestId('debug-step-button')).not.toBeDisabled()
  })

  it('clicking Step fires onStep', async () => {
    const user = setupUser()
    const onStep = vi.fn()
    render(<DebugPanel {...defaultProps} isPaused={true} onStep={onStep} />)
    await user.click(screen.getByTestId('debug-step-button'))
    expect(onStep).toHaveBeenCalledOnce()
  })

  it('clicking StepInto fires onStepInto', async () => {
    const user = setupUser()
    const onStepInto = vi.fn()
    render(<DebugPanel {...defaultProps} isPaused={true} onStepInto={onStepInto} />)
    await user.click(screen.getByTestId('debug-step-into-button'))
    expect(onStepInto).toHaveBeenCalledOnce()
  })

  it('clicking StepOver fires onStepOver', async () => {
    const user = setupUser()
    const onStepOver = vi.fn()
    render(<DebugPanel {...defaultProps} isPaused={true} onStepOver={onStepOver} />)
    await user.click(screen.getByTestId('debug-step-over-button'))
    expect(onStepOver).toHaveBeenCalledOnce()
  })

  it('clicking Resume fires onResume', async () => {
    const user = setupUser()
    const onResume = vi.fn()
    render(<DebugPanel {...defaultProps} isPaused={true} onResume={onResume} />)
    await user.click(screen.getByTestId('debug-resume-button'))
    expect(onResume).toHaveBeenCalledOnce()
  })

  it('Kill button is enabled for Paused session', () => {
    const session = makeSession({ status: 'Paused' })
    render(<DebugPanel {...defaultProps} session={session} isPaused={true} />)
    expect(screen.getByTestId('debug-kill-button')).not.toBeDisabled()
  })

  it('Kill button is enabled for Running session', () => {
    const session = makeSession({ status: 'Running' })
    render(<DebugPanel {...defaultProps} session={session} />)
    expect(screen.getByTestId('debug-kill-button')).not.toBeDisabled()
  })

  it('Kill button is disabled for Completed session', () => {
    const session = makeSession({ status: 'Completed' })
    render(<DebugPanel {...defaultProps} session={session} />)
    expect(screen.getByTestId('debug-kill-button')).toBeDisabled()
  })

  it('shows a failed run as Failed, in the error colour, with Kill disabled', () => {
    const session = makeSession({ status: 'Failed' })
    render(<DebugPanel {...defaultProps} session={session} />)
    expect(screen.getByText('Failed').closest('.MuiChip-root')).toHaveClass('MuiChip-colorError')
    expect(screen.getByTestId('debug-kill-button')).toBeDisabled()
  })

  it('clicking Kill fires onKill', async () => {
    const user = setupUser()
    const onKill = vi.fn()
    const session = makeSession({ status: 'Running' })
    render(<DebugPanel {...defaultProps} session={session} onKill={onKill} />)
    await user.click(screen.getByTestId('debug-kill-button'))
    expect(onKill).toHaveBeenCalledOnce()
  })

  it('shows current pause node id when paused', () => {
    render(
      <DebugPanel {...defaultProps} currentPauseNodeId="node-42" isPaused={true} />,
    )
    expect(screen.getByText('Block node-42')).toBeInTheDocument()
    expect(screen.getByText(/Paused at:/i)).toBeInTheDocument()
  })

  it('does not show pause info when not paused', () => {
    render(<DebugPanel {...defaultProps} currentPauseNodeId={null} />)
    expect(screen.queryByText(/Paused at:/i)).not.toBeInTheDocument()
  })

  it('shows Inputs section when latest snapshot has inputs', async () => {
    const user = setupUser()
    const snapshot = makeSnapshot('n3')
    render(<DebugPanel {...defaultProps} latestSnapshot={snapshot} isPaused={true} />)
    await user.click(screen.getByText('Inputs'))
    expect(screen.getByText(/"param1"/)).toBeInTheDocument()
    expect(screen.getByText(/"value1"/)).toBeInTheDocument()
  })

  it('shows Variables section when latest snapshot has variables', async () => {
    const user = setupUser()
    const snapshot = makeSnapshot('n3')
    render(<DebugPanel {...defaultProps} latestSnapshot={snapshot} isPaused={true} />)
    await user.click(screen.getByText('Variables in scope'))
    expect(screen.getByText(/"result"/)).toBeInTheDocument()
  })

  it('does not show Inputs section when no snapshot', () => {
    render(<DebugPanel {...defaultProps} latestSnapshot={null} />)
    expect(screen.queryByText('Inputs')).not.toBeInTheDocument()
  })

  it('shows "No snapshots" message when trace is empty', () => {
    render(<DebugPanel {...defaultProps} snapshots={[]} />)
    expect(screen.getByText(/No snapshots captured yet/i)).toBeInTheDocument()
  })

  it('renders trace entries for each snapshot', () => {
    const snapshots = [makeSnapshot('n1', 'snap-1'), makeSnapshot('n2', 'snap-2')]
    render(<DebugPanel {...defaultProps} snapshots={snapshots} />)
    expect(screen.getByText('Block n1')).toBeInTheDocument()
    expect(screen.getByText('Block n2')).toBeInTheDocument()
  })

  it('clicking trace entry calls onFocusNode', async () => {
    const user = setupUser()
    const onFocusNode = vi.fn()
    const snapshots = [makeSnapshot('node-clicked', 'snap-3')]
    render(
      <DebugPanel {...defaultProps} snapshots={snapshots} onFocusNode={onFocusNode} />,
    )
    await user.click(screen.getByText('Block node-clicked'))
    expect(onFocusNode).toHaveBeenCalledWith('node-clicked')
  })

  it('says that a draft breakpoint does not hold only while the draft differs', () => {
    const { rerender } = render(<DebugPanel {...defaultProps} draftDiffers />)
    expect(screen.getByText(/uses the published version/i)).toBeInTheDocument()
    rerender(<DebugPanel {...defaultProps} draftDiffers={false} />)
    expect(screen.queryByText(/uses the published version/i)).not.toBeInTheDocument()
  })

  it('shows empty breakpoints message when none set', () => {
    render(<DebugPanel {...defaultProps} breakpoints={[]} />)
    fireEvent.click(screen.getByText(/Breakpoints \(0\)/i))
    expect(screen.getByText(/No breakpoints set/i)).toBeInTheDocument()
  })

  it('renders breakpoint nodes with red dot indicator', async () => {
    const user = setupUser()
    render(<DebugPanel {...defaultProps} breakpoints={['bp-node-1', 'bp-node-2']} />)
    expect(screen.getByText(/Breakpoints \(2\)/i)).toBeInTheDocument()
    await user.click(screen.getByText(/Breakpoints \(2\)/i))
    expect(screen.getByText('Block bp-node-1')).toBeInTheDocument()
    expect(screen.getByText('Block bp-node-2')).toBeInTheDocument()
  })

  it('calls onClose when close button clicked', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    render(<DebugPanel {...defaultProps} onClose={onClose} />)
    await user.click(screen.getByLabelText('Close debug panel'))
    expect(onClose).toHaveBeenCalledOnce()
  })

  it('says why the last command did not take effect', () => {
    render(<DebugPanel {...defaultProps} commandError="The debugger did not apply the command: WrongState while Completed." />)
    expect(screen.getByTestId('debug-command-error')).toHaveTextContent(/WrongState/)
  })

  it('says that a lost session no longer follows the run, and claims no state for it', () => {
    render(<DebugPanel {...defaultProps} session={null} isConnected sessionLost />)

    expect(screen.getByTestId('debug-session-lost')).toHaveTextContent(/A run that was paused either goes on or is cancelled/)
    expect(screen.queryByText('Connected')).not.toBeInTheDocument()
    expect(screen.queryByText('Running')).not.toBeInTheDocument()
    expect(screen.getByTestId('debug-kill-button')).toBeDisabled()
  })

  it('shows no refusal when the last command took effect', () => {
    render(<DebugPanel {...defaultProps} commandError={null} />)
    expect(screen.queryByTestId('debug-command-error')).not.toBeInTheDocument()
  })

  it('shows session id truncated in footer', () => {
    const session = makeSession()
    render(<DebugPanel {...defaultProps} session={session} />)
    expect(screen.getByText(/Session: session-/i)).toBeInTheDocument()
  })
})
