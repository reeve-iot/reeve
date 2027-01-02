import type { ExpressionAutocompleteNode, InsertableValue } from '../automations/workflow-editor/components/ExpressionEditor'

const GONE_DEVICE = 'a device that no longer exists or that you cannot view'
const GONE_HELPER = 'a helper that no longer exists or that you cannot view'

const ID_READ = /(\$\{\s*)?\b(device|deviceRaw|helper)\.([0-9a-fA-F]{32})((?:\.\w+)*)(\s*\})?/g
const ID = /^[0-9a-fA-F]{32}$/
export const ID_IN_EXPRESSION = /\$\{\s*(device|deviceRaw|helper)\.([0-9a-fA-F]{32})(?![0-9A-Za-z_])/g

type Root = 'device' | 'deviceRaw' | 'helper'

const childrenOf = (schema: readonly ExpressionAutocompleteNode[], root: Root) =>
  schema.find((node) => node.name === root)?.children ?? []

const labelOf = (node: ExpressionAutocompleteNode) => node.label ?? node.name

const referenceOf = (node: ExpressionAutocompleteNode) => node.reference ?? node.name

const read = (root: Root, node: ExpressionAutocompleteNode, path: string) =>
  '${' + [root, referenceOf(node), path].filter(Boolean).join('.') + '}'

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

export interface NamedReference {
  name: string
  gone: boolean
}

export function shownAt(body: string, position: number, names: ReferenceNames): string {
  for (const match of body.matchAll(ID_IN_EXPRESSION)) {
    const [whole, root = '', id = ''] = match
    const end = match.index + whole.length
    if (position < end - id.length || position >= end) continue
    const named = names.of(root, id, body[end] === '.')
    if (named !== undefined) return named.name
  }
  const rest = body.slice(position)
  if (rest.trim() === '') return 'the end of the text'
  const character = String.fromCodePoint(rest.codePointAt(0)!)
  return character.trim() === '' ? 'a space' : character
}

export interface ReferenceNames {
  of: (root: string, id: string, followedByPath: boolean) => NamedReference | undefined
  text: (message: string) => string
  dependency: (key: string) => string
}

const UNNAMED: ReferenceNames = { of: () => undefined, text: (message) => message, dependency: (key) => key }

export function referenceNames(schema: readonly ExpressionAutocompleteNode[] | undefined): ReferenceNames {
  if (!schema) return UNNAMED

  const roots = new Set(schema.map((node) => node.name))
  const labels = (root: Root) =>
    new Map(childrenOf(schema, root).flatMap((node) =>
      node.reference ? [[node.reference.toLowerCase(), labelOf(node)] as const] : []))
  const devices = labels('device')
  const rawDevices = labels('deviceRaw')
  const helpers = labels('helper')

  const found = (name: string | undefined, gone: string): NamedReference =>
    name === undefined ? { name: gone, gone: true } : { name, gone: false }

  const of = (root: string, id: string, followedByPath: boolean) => {
    if (!roots.has(root)) return undefined
    const key = id.toLowerCase()
    if (root === 'device') return found(devices.get(key), GONE_DEVICE)
    if (root === 'deviceRaw') return found(rawDevices.get(key) ?? devices.get(key), GONE_DEVICE)
    return found(helpers.get(key) ?? (followedByPath ? devices.get(key) : undefined), GONE_HELPER)
  }

  const describe = (root: string, id: string, path: string) => {
    const named = of(root, id, path !== '')
    if (named === undefined) return undefined
    const member = root === 'deviceRaw' ? 'raw data' : path
    return root !== 'helper' && member ? `${named.name} → ${member}` : named.name
  }

  return {
    of,
    text: (message) => message.replace(ID_READ, (match, _open, root: string, id: string, path: string) =>
      describe(root, id, path.slice(1)) ?? match),
    dependency: (key) => {
      const [root = '', id = '', ...path] = key.split(':')
      return (ID.test(id) ? describe(root, id, path.join('.')) : undefined) ?? key
    },
  }
}
