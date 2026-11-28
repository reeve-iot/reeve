import { describe, it, expect } from 'vitest'
import { readStoredPortType } from './portUtils'
import { readServedPortTypes } from '../library/portTypes'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../../test/portTypeVocabulary'

const portTypes = readServedPortTypes(SERVED_PORT_TYPE_VOCABULARY)

describe('readStoredPortType', () => {
  it('canonicalises a host type written in the backend dialect', () => {
    expect(readStoredPortType(portTypes, 'Collection<device>')).toBe('Collection<Device>')
    expect(readStoredPortType(portTypes, 'device')).toBe('Device')
  })

  it('leaves an absent or non-text type blank for the validators to report', () => {
    expect(readStoredPortType(portTypes, undefined)).toBe('')
    expect(readStoredPortType(portTypes, 7)).toBe('')
  })
})
