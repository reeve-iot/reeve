import type { UnavailableBlockText } from '@reeve-iot/workflow-mui'
import { capabilitySwitches, capabilitySwitchSetting } from '../../contracts/capabilitySwitches'

const SCRIPT_BLOCK_TYPE_ID = 'csharpscript'

export function isScriptBlockId(blockTypeId: string): boolean {
  return blockTypeId.toLowerCase() === SCRIPT_BLOCK_TYPE_ID
}

function everyCasing(value: unknown, name: string): unknown[] {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return []
  const wanted = name.toLowerCase()
  return Object.entries(value).filter(([key]) => key.toLowerCase() === wanted).map(([, found]) => found)
}

function canvasHoldsScriptBlock(canvas: unknown): boolean {
  return everyCasing(canvas, 'nodes').some((nodes) => Array.isArray(nodes) && nodesHoldScriptBlock(nodes))
}

export function nodesHoldScriptBlock(nodes: readonly unknown[]): boolean {
  return nodes.some(
    (node) =>
      [...everyCasing(node, 'blockTypeId'), ...everyCasing(node, 'type')].some(
        (blockTypeId) => typeof blockTypeId === 'string' && isScriptBlockId(blockTypeId),
      ) ||
      everyCasing(node, 'subCanvases').some(
        (subCanvases) =>
          !!subCanvases && typeof subCanvases === 'object' && Object.values(subCanvases).some(canvasHoldsScriptBlock),
      ),
  )
}

export function definitionHoldsScriptBlock(definitionJson: string | null | undefined): boolean {
  if (!definitionJson) return false
  try {
    return canvasHoldsScriptBlock(JSON.parse(definitionJson))
  } catch {
    return false
  }
}

const SCRIPTING_SWITCHED_OFF = `The deployment turned ${capabilitySwitches.cSharpScripting.label} off (${capabilitySwitchSetting('cSharpScripting')} is false)`

export const SCRIPTING_SWITCHED_OFF_TOOLTIP = `${SCRIPTING_SWITCHED_OFF}, so this block cannot be used.`

export const SCRIPTING_OFF_BADGE = 'Scripting off'

export interface ScriptHolding {
  published: boolean
  draft: boolean
  hasPublishedVersion: boolean
}

export function scriptHolderNotice({ published, draft, hasPublishedVersion }: ScriptHolding): string | null {
  const block = 'a C# script block'
  if (published && draft)
    return `This workflow contains ${block}. ${SCRIPTING_SWITCHED_OFF}, so the published version cannot run, and a version that holds the block cannot be saved or published.`
  if (published)
    return `The published version of this workflow contains ${block}. ${SCRIPTING_SWITCHED_OFF}, so it cannot run until a version without the block is published.`
  if (draft && hasPublishedVersion)
    return `The unpublished draft of this workflow contains ${block}. ${SCRIPTING_SWITCHED_OFF}, so the draft cannot be saved or published while it holds the block. The published version does not hold it and still runs.`
  if (draft)
    return `This workflow contains ${block}. ${SCRIPTING_SWITCHED_OFF}, so it cannot be saved or published while it holds the block.`
  return null
}

export const SCRIPTING_ON_REMEDY = 'Scripting comes back when the deployment configuration switches it on and the host restarts.'

export function describeUnavailableScriptBlock(node: { blockTypeId: string }): Partial<UnavailableBlockText> | undefined {
  if (!isScriptBlockId(node.blockTypeId)) return undefined
  return {
    title: 'C# script (scripting off)',
    reason: `${SCRIPTING_SWITCHED_OFF}, so this block cannot be edited or run, and the workflow cannot be saved or published while it holds the block. Select the block and press Delete to save the workflow without it.`,
  }
}
