export interface ProjectionCall {
  sourceNodeId: string
  output: string
  path: string
  type: string
  jsonText: boolean
}

const CALL = /^(jsonPath|jsonPathText)\(\$\{previous\.([^.}]+)\.([^}]+)\}, "([^"\\]*)", "([^"\\]*)"\)$/

export function writeProjectionCall(call: ProjectionCall): { ok: true; body: string } | { ok: false; message: string } {
  if (/["\\]/.test(call.path) || /["\\]/.test(call.type)) {
    return { ok: false, message: 'A path or type with a quote or a backslash cannot be written into an expression.' }
  }
  const name = call.jsonText ? 'jsonPathText' : 'jsonPath'
  return { ok: true, body: `${name}(\${previous.${call.sourceNodeId}.${call.output}}, "${call.path}", "${call.type}")` }
}

export function readProjectionCall(body: string): ProjectionCall | undefined {
  const match = CALL.exec(body)
  if (!match) return undefined
  const [, name, sourceNodeId, output, path, type] = match
  return { sourceNodeId, output, path, type, jsonText: name === 'jsonPathText' }
}
