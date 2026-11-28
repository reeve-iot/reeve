import { LIBRARY_LITERAL_FORMS, formatPortTerm, namesTypeParameter, parsePortTerm } from '@reeve-iot/workflow-core'
import type { PortTerm, PortTypeRegistry } from '@reeve-iot/workflow-core'

export interface ProjectionTypeParts {
  scalar: string
  nullable: boolean
  collection: boolean
}

export function projectionScalars(registry: PortTypeRegistry): string[] {
  return registry.list()
    .map((definition) => definition.name)
    .filter((name) => {
      const folded = name.toLowerCase()
      return Object.hasOwn(LIBRARY_LITERAL_FORMS, folded) && folded !== 'json'
    })
}

const isScalarAtom = (term: PortTerm, scalars: readonly string[]): term is PortTerm & { kind: 'atom' } =>
  term.kind === 'atom' && scalars.some((scalar) => scalar.toLowerCase() === term.name.toLowerCase())

export function readProjectionType(text: string, registry: PortTypeRegistry): ProjectionTypeParts | undefined {
  const parsed = parsePortTerm(text)
  if (!parsed.ok) return undefined
  const scalars = projectionScalars(registry)
  const { term } = parsed
  if (isScalarAtom(term, scalars)) {
    return { scalar: registry.normalize(term.name), nullable: term.nullable, collection: false }
  }
  if (term.kind === 'constructor' && term.name === 'Collection' && !term.nullable && isScalarAtom(term.argument, scalars)) {
    return { scalar: registry.normalize(term.argument.name), nullable: term.argument.nullable, collection: true }
  }
  return undefined
}

export function writeProjectionType(parts: ProjectionTypeParts): string {
  const element: PortTerm = { kind: 'atom', name: parts.scalar, nullable: parts.nullable }
  return formatPortTerm(parts.collection ? { kind: 'constructor', name: 'Collection', argument: element, nullable: false } : element)
}

export function projectionTypeMode(targetType: string | undefined): 'required' | 'optional' | 'hidden' {
  if (targetType === undefined) return 'required'
  return namesTypeParameter(targetType) ? 'optional' : 'hidden'
}
