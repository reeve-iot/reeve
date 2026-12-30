import { describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import { render } from '../../test/render'
import { apiClient } from '../../lib/api'
import { DroppedSecretsNotice } from './DroppedSecretsNotice'
import { MissingReferenceList } from './MissingReferenceList'
import { WorkflowSaveAnswerSummary } from './WorkflowSaveAnswerSummary'

const definition = (displayName?: string) => ({
  definitionJson: JSON.stringify({
    nodes: [{
      id: 'loop',
      blockTypeId: 'ForLoop',
      displayName: 'Every room',
      subCanvases: { Body: { nodes: [{ id: 'http', blockTypeId: 'HttpRequest', displayName }] } },
    }],
    edges: [],
  }),
}) as never

const answering = (displayName?: string) =>
  vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(definition(displayName))

describe('blocks named by the lists around a workflow', () => {
  it('names the block whose secret was not imported', async () => {
    answering('Ask the meter')

    render(<DroppedSecretsNotice workflowId="wf" drops={[
      { canvasPath: 'loop/Body', nodeId: 'http', input: 'Headers', key: 'Authorization', edgeId: null, reason: 'masked' },
    ]} />)

    expect(await screen.findByText(/on block 'Ask the meter'/)).toBeInTheDocument()
  })

  it.each([
    ['Ask the meter', 'Workflow block “Ask the meter”'],
    [undefined, 'Workflow block “http”'],
  ])('names the block of a removed reference, called %s', async (displayName, text) => {
    const get = answering(displayName)

    render(<MissingReferenceList workflowId="wf" triggerIds={[]} references={[
      { location: 'workflow:node:http:DeviceId', kind: 'device', targetId: 'd1' } as never,
    ]} />)

    await vi.waitFor(() => expect(get).toHaveBeenCalled())
    expect(await screen.findByText((_, element) => element?.tagName === 'LI' && element.textContent!.startsWith(text))).toBeInTheDocument()
  })

  it.each([
    ['scene', 'workflow:node:http:Scene'],
    ['workflow', 'workflow:node:http:WorkflowId'],
    ['geofence', 'trigger:t1'],
  ])('says that a %s was removed', async (kind, location) => {
    answering()

    render(<MissingReferenceList workflowId="wf" triggerIds={['t1']} references={[{ location, kind, targetId: 'x' } as never]} />)

    expect(screen.getByText(`Refers to 1 removed ${kind}`)).toBeInTheDocument()
    expect(await screen.findByRole('listitem')).toHaveTextContent(`: removed ${kind}`)
  })

  it('names the block and its container in a diagnostic of a save', async () => {
    answering('Ask the meter')

    render(<WorkflowSaveAnswerSummary workflowId="wf" outcome="DraftDoesNotCompile" versionNumber={null} diagnostics={[
      { ruleId: 'some-rule', message: 'Broken', nodeId: 'http', portName: null, canvasPath: [{ nodeId: 'loop', branchName: 'Body' }] },
    ]} />)

    expect(await screen.findByText("Broken (some-rule, block 'Ask the meter' in Body of 'Every room')")).toBeInTheDocument()
  })
})
