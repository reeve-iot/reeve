import type { CanvasPathSegment } from '@reeve-iot/workflow-core'
import { z } from 'zod'

const callFrameSchema = z.object({
  node: z.string(),
  workflowId: z.string(),
  versionId: z.string(),
})

const callStackSchema = z.union([z.array(callFrameSchema).min(1), z.array(z.string())])

export type CallFrame = z.infer<typeof callFrameSchema>

export type CallStack =
  | { kind: 'frames'; frames: CallFrame[] }
  | { kind: 'names'; names: string[] }

export function parseCallStack(text: string | null | undefined): CallStack | null {
  if (!text) return null

  let value: unknown
  try {
    value = JSON.parse(text)
  } catch {
    return null
  }

  const parsed = callStackSchema.safeParse(value)
  if (!parsed.success) return null

  return parsed.data.every((item) => typeof item === 'string')
    ? { kind: 'names', names: parsed.data as string[] }
    : { kind: 'frames', frames: parsed.data as CallFrame[] }
}

export function callBlockId(node: string): string {
  const segment = node.slice(node.lastIndexOf('/') + 1)
  const branch = segment.lastIndexOf('@')
  return branch > 0 ? segment.slice(0, branch) : segment
}

export function callFramesOf(text: string | null | undefined): CallFrame[] {
  const stack = parseCallStack(text)
  return stack?.kind === 'frames' ? stack.frames : []
}

const CALLEE_ROOT_BRANCH = 'callee'

export function callBlockSite(node: string): { canvasPath: CanvasPathSegment[]; id: string } {
  const segments = node.split('/').map((segment) => {
    const branch = segment.lastIndexOf('@')
    return branch > 0 ? { id: segment.slice(0, branch), branch: segment.slice(branch + 1) } : { id: segment, branch: '' }
  })
  const local = segments.slice(Math.max(0, segments.findLastIndex((segment) => segment.branch === CALLEE_ROOT_BRANCH)))
  return {
    canvasPath: local.slice(1).map((segment, i) => ({ nodeId: local[i]!.id, branchName: segment.branch })),
    id: local.at(-1)!.id,
  }
}
