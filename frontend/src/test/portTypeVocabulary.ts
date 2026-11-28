import type { PortTypeVocabularyResponse } from '../contracts/generated/automations'
import { DEVICE_SUBTYPES } from '../features/automations/deviceSubtypes'
import { CHANNEL_ATOMS } from '../features/automations/propertyTargets'

const idRecord = (name: string, widensTo: string[] = []) => ({
  name,
  owner: 'host',
  aliases: [],
  widensTo,
  implements: ['Equatable', 'JsonSerializable'],
  literal: { gradedAs: 'String', format: 'Uuid' },
})

export const SERVED_PORT_TYPE_VOCABULARY: PortTypeVocabularyResponse = {
  generation: 0,
  types: [
    { name: 'Boolean', owner: 'library', aliases: ['bool', 'boolean'], widensTo: [], implements: ['Equatable', 'JsonSerializable'], literal: { gradedAs: 'Boolean', format: null } },
    { name: 'DateTime', owner: 'library', aliases: ['datetime'], widensTo: [], implements: ['Comparable', 'Equatable', 'JsonSerializable'], literal: { gradedAs: 'String', format: 'DateTime' } },
    idRecord('Device'),
    ...DEVICE_SUBTYPES.map((name) => idRecord(name, ['Device'])),
    ...CHANNEL_ATOMS.map(({ name }) => ({
      name,
      owner: 'host',
      aliases: [],
      widensTo: ['Property<Boolean>'],
      implements: ['Equatable', 'JsonSerializable'],
      literal: { gradedAs: 'Json', format: null },
    })),
    { name: 'Int', owner: 'library', aliases: ['int'], widensTo: ['Number'], implements: ['Numeric', 'Comparable', 'Equatable', 'JsonSerializable'], literal: { gradedAs: 'Int', format: null } },
    { name: 'Json', owner: 'library', aliases: ['json'], widensTo: [], implements: ['JsonSerializable'], literal: { gradedAs: 'Json', format: null } },
    { name: 'Number', owner: 'library', aliases: ['number'], widensTo: [], implements: ['Numeric', 'Comparable', 'Equatable', 'JsonSerializable'], literal: { gradedAs: 'Number', format: null } },
    idRecord('Room'),
    idRecord('Scene'),
    { name: 'String', owner: 'library', aliases: ['string'], widensTo: [], implements: ['Comparable', 'Equatable', 'JsonSerializable'], literal: { gradedAs: 'String', format: null } },
  ],
  constructors: [
    { name: 'Collection', owner: 'library', variance: 'covariant', arity: 1, key: null, allowedArguments: null, implements: ['Iterable'], literal: null },
    { name: 'Map', owner: 'library', variance: 'covariant', arity: 2, key: 'String', allowedArguments: null, implements: [], literal: null },
    {
      name: 'Property',
      owner: 'host',
      variance: 'invariant',
      arity: 1,
      key: null,
      allowedArguments: ['Boolean', 'Number', 'String', 'Collection<String>'],
      implements: ['Equatable', 'JsonSerializable'],
      literal: { gradedAs: 'Json', format: null },
    },
  ],
  capabilities: [
    { name: 'Iterable', associated: ['Item'] },
    { name: 'Numeric', associated: null },
    { name: 'Comparable', associated: null },
    { name: 'Equatable', associated: null },
    { name: 'JsonSerializable', associated: null },
  ],
  secretCodec: true,
}
