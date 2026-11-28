import { describe, expect, it } from 'vitest'
import { parsePortTerm } from '@reeve-iot/workflow-core'
import { readServedPortTypes } from './portTypes'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../../test/portTypeVocabulary'

const hostType = (entry: Record<string, unknown>) =>
  ({ owner: 'host', aliases: [], widensTo: [], implements: [], literal: null, ...entry })
const served = (types: unknown[]) => ({ ...SERVED_PORT_TYPE_VOCABULARY, types: [...SERVED_PORT_TYPE_VOCABULARY.types, ...types] })

describe('readServedPortTypes', () => {
  it('reads the served vocabulary into a registry that knows Reeve’s own types and their collections', () => {
    const portTypes = readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY)

    const names = portTypes.list().map((t) => t.name)
    expect(names).toEqual(expect.arrayContaining(['Device', 'Room', 'Scene']))
    expect(names).not.toContain('DeviceCapability')
    expect(names).toEqual(expect.arrayContaining(['Collection<Device>', 'Collection<Room>']))
    expect(portTypes.normalize('Collection<device>')).toBe('Collection<Device>')
    expect(portTypes.normalize('bool')).toBe('Boolean')
    expect(portTypes.isLiteralOf('3f2504e0-4f89-11d3-9a0c-0305e82c3301', 'Device')).toBe(true)
    expect(portTypes.isLiteralOf(7, 'Device')).toBe(false)
  })

  it('admits a Property term over exactly the four arguments the server lists, and reads its literal as JSON', () => {
    const portTypes = readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY)

    const refusalOf = (text: string) => {
      const parsed = parsePortTerm(text)
      if (!parsed.ok) throw new Error(`'${text}' does not parse`)
      return portTypes.refusalOf(parsed.term)
    }

    for (const argument of ['Boolean', 'Number', 'String', 'Collection<String>']) {
      expect(refusalOf(`Property<${argument}>`)).toBeUndefined()
    }
    expect(refusalOf('Property<Int>')).toBeDefined()
    expect(refusalOf('Property<Collection<Number>>')).toBeDefined()
    expect(portTypes.literalFormOf('Property')).toEqual(expect.objectContaining({ gradedAs: 'Json' }))
    expect(portTypes.isLiteralOf({ deviceId: '3f2504e0-4f89-11d3-9a0c-0305e82c3301', key: 'light.isOn' }, 'Property<Boolean>')).toBe(true)
  })

  it.each([true, false])('says whether the server can protect a secret header: %s', (secretCodec) => {
    expect(readServedPortTypes({ ...SERVED_PORT_TYPE_VOCABULARY, secretCodec }).secretCodec).toBe(secretCodec)
  })

  it('answers only what the server published: a type it does not list is unknown', () => {
    const portTypes = readServedPortTypes({ ...SERVED_PORT_TYPE_VOCABULARY, types: SERVED_PORT_TYPE_VOCABULARY.types.filter((t) => t.name !== 'Scene') })

    expect(portTypes.has('Scene')).toBe(false)
    expect(portTypes.has('Device')).toBe(true)
  })

  it.each([
    ['a body with no types', {}, /types/],
    ['a types member that is not a list', { types: 'Device' }, /types/],
    ['an entry with no aliases', served([{ ...hostType({ name: 'Gate' }), aliases: undefined }]), /aliases/],
    ['an alias that is not text', served([hostType({ name: 'Gate', aliases: [7] })]), /aliases/],
    ['a name that does not parse', served([hostType({ name: 'Gate<' })]), /Gate</],
    ['a name published twice', served([hostType({ name: 'Device' })]), /Duplicate port type 'Device'/],
    ['an alias onto a collection', served([hostType({ name: 'Collection<Room>', aliases: ['rooms'] })]), /Collection<Room>/],
  ])('refuses %s, naming what is wrong', (_, body, reason) => {
    expect(() => readServedPortTypes(body)).toThrow(reason)
  })
})
