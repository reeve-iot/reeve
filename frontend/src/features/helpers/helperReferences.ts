import type { ExpressionAutocompleteNode, InsertableValue } from '../automations/workflow-editor/components/ExpressionEditor'

const GONE_DEVICE = 'a device that no longer exists or that you cannot view'
const GONE_HELPER = 'a helper that no longer exists or that you cannot view'

const ID_READ = /(\$\{\s*)?\b(device|deviceRaw|helper)\.([0-9a-fA-F]{32})((?:\.\w+)*)(\s*\})?/g
const ID = /^[0-9a-fA-F]{32}$/

type Root = 'device' | 'deviceRaw' | 'helper'

const childrenOf = (schema: readonly ExpressionAutocompleteNode[], root: Root) =>
  schema.find((node) => node.name === root)?.children ?? []

const labelOf = (node: ExpressionAutocompleteNode) => node.label ?? node.name

const referenceOf = (node: ExpressionAutocompleteNode) => node.reference ?? node.name

const read = (root: Root, node: ExpressionAutocompleteNode, path: string) =>
  '${' + [root, referenceOf(node), path].filter(Boolean).join('.') + '}'

export const editorSchema = (schema: readonly ExpressionAutocompleteNode[]): ExpressionAutocompleteNode[] =>
  schema.map((root) =>
    root.name === 'helper'
      ? { ...root, children: root.children?.map((helper) => ({ ...helper, reference: null })) ?? null }
      : root)

const hint = (...parts: (string | null | undefined)[]) => parts.filter(Boolean).join(' — ')

export function helperValues(schema: readonly ExpressionAutocompleteNode[]): InsertableValue[] {
  const value = (text: string, label: string, hint: string | null | undefined): InsertableValue =>
    ({ key: text.slice(2, -1), label, read: text, hint })
  return [
    ...childrenOf(schema, 'device').flatMap((device) =>
      (device.children ?? []).flatMap((type) =>
        (type.children ?? []).map((member) => value(
          read('device', device, `${type.name}.${member.name}`),
          `${labelOf(device)} → ${type.name}.${member.name}`,
          hint(member.type, device.description),
        )))),
    ...childrenOf(schema, 'deviceRaw').map((device) =>
      value(read('deviceRaw', device, ''), `${labelOf(device)} → raw data`, hint(device.type, device.description))),
    ...childrenOf(schema, 'helper').map((helper) =>
      value(read('helper', helper, ''), labelOf(helper), hint(helper.type, helper.description))),
  ]
}

export const mentionsId = (message: string) => message.search(ID_READ) >= 0

export interface ReferenceNames {
  reads: (body: string) => string[]
  text: (message: string) => string
  dependency: (key: string) => string
}

export function referenceNames(schema: readonly ExpressionAutocompleteNode[] | undefined): ReferenceNames {
  if (!schema) return { reads: () => [], text: (message) => message, dependency: (key) => key }

  const labels = (root: Root) =>
    new Map(childrenOf(schema, root).flatMap((node) =>
      node.reference ? [[node.reference.toLowerCase(), labelOf(node)] as const] : []))
  const devices = labels('device')
  const helpers = labels('helper')

  const describe = (root: string, id: string, path: string) => {
    if (root === 'helper') return helpers.get(id.toLowerCase()) ?? GONE_HELPER
    const device = devices.get(id.toLowerCase()) ?? GONE_DEVICE
    const member = root === 'deviceRaw' ? 'raw data' : path
    return member ? `${device} → ${member}` : device
  }

  return {
    reads: (body) => [...new Set([...body.matchAll(ID_READ)]
      .filter(([, open]) => open !== undefined)
      .map(([, , root = '', id = '', path = '']) => describe(root, id, path.slice(1))))],
    text: (message) => message.replace(ID_READ, (_match, _open, root: string, id: string, path: string) =>
      describe(root, id, path.slice(1))),
    dependency: (key) => {
      const [root = '', id = '', ...path] = key.split(':')
      return ID.test(id) ? describe(root, id, path.join('.')) : key
    },
  }
}
