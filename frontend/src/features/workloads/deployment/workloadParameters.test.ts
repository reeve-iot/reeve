import { describe, expect, it } from 'vitest'
import type { WorkloadReservedParameterDescriptor } from '../../../contracts/generated/workloads'
import {
  enumOptionLabel,
  groupParametersBySection,
  mergeReservedParameters,
  parseEditableParametersForWorkload,
  parseDeploymentParameters,
  RESERVED_NETWORK_SECTION,
  RESERVED_SECURITY_SECTION,
  resolveCurrentNodeSelector,
  parameterRenderLayout,
  sectionSlug,
  type ParameterSection,
} from './workloadParameters'

describe('parameter switches', () => {
  const switchParameter = {
    name: 'source',
    type: 'enum',
    section: 'Radio',
    enumValues: ['none', 'proxy', 'esp'],
    default: 'none',
    widget: 'radio',
    enumLabels: { proxy: 'Proxy' },
    reveals: { proxy: ['Radio: proxy'], esp: [' Radio: ESP32 '] },
  }
  const parameters = [
    { name: 'global', type: 'text' },
    switchParameter,
    { name: 'proxyUrl', type: 'text', section: 'Radio: proxy' },
    { name: 'espHost', type: 'text', section: 'Radio: ESP32' },
  ]

  function sections(overrides: Record<string, unknown> = {}) {
    const entries = parameters.map((parameter) =>
      parameter.name === 'source' ? { ...parameter, ...overrides } : parameter,
    )
    const json = JSON.stringify({ deployment: { workloads: [{ id: 'w', parameters: entries }] } })
    return groupParametersBySection(parseEditableParametersForWorkload(json, 'w'))
  }

  function parse(parametersToParse: unknown[]) {
    const json = JSON.stringify({ deployment: { workloads: [{ id: 'w', parameters: parametersToParse }] } })
    return parseEditableParametersForWorkload(json, 'w')
  }

  const titles = (groups: ParameterSection[]) => groups.map((group) => group.title)

  it('parses enum labels and uses the value when no label exists', () => {
    const parameter = parse([switchParameter])[0]
    expect(parameter.enumWidget).toBe('radio')
    expect(enumOptionLabel(parameter, 'proxy')).toBe('Proxy')
    expect(enumOptionLabel(parameter, 'esp')).toBe('esp')
    const builtIns = parse([{ ...switchParameter, enumValues: ['constructor', 'toString'], enumLabels: {} }])[0]
    expect(enumOptionLabel(builtIns, 'constructor')).toBe('constructor')
    expect(enumOptionLabel(builtIns, 'toString')).toBe('toString')
  })

  it('reveals matching sections and uses a default when the current value is not a string', () => {
    expect(titles(parameterRenderLayout(sections({ default: 'proxy' }), {}))).toEqual([null, 'Radio'])
    expect(parameterRenderLayout(sections({ default: 'proxy' }), {}).find((s) => s.title === 'Radio')?.revealedAfter.get('source')?.[0].title).toBe('Radio: proxy')
    expect(parameterRenderLayout(sections(), { source: 'esp' }).find((s) => s.title === 'Radio')?.revealedAfter.get('source')?.[0].title).toBe('Radio: ESP32')
    const noneLayout = parameterRenderLayout(sections(), { source: 'none' })
    expect(noneLayout.find((s) => s.title === 'Radio')?.revealedAfter.get('source')).toBeUndefined()
    const constructorSwitch = sections({ name: 'constructor', default: 'proxy' })
    expect(
      parameterRenderLayout(constructorSwitch, { constructor: Object } as unknown as Record<string, string>)[1]
        ?.revealedAfter.get('constructor')?.[0].title,
    ).toBe('Radio: proxy')
  })

  it('places revealed sections after the switch in reveals order and keeps ordinary section order', () => {
    const groups = groupParametersBySection(parse([
      { name: 'before', type: 'text', section: 'Before' },
      { ...switchParameter, reveals: { proxy: ['Second', 'First'] } },
      { name: 'after', type: 'text', section: 'After' },
      { name: 'firstField', type: 'text', section: 'First' },
      { name: 'secondField', type: 'text', section: 'Second' },
    ]))
    const layout = parameterRenderLayout(groups, { source: 'proxy' })
    expect(titles(layout)).toEqual(['Before', 'Radio', 'After'])
    expect(layout.find((section) => section.title === 'Radio')?.revealedAfter.get('source')?.map((s) => s.title))
      .toEqual(['Second', 'First'])
    expect(layout.flatMap((section) => section.parameters.map((p) => p.name))).not.toContain('firstField')
  })

  it('nests a shared revealed section only once in the combined multi-workload layout', () => {
    const combined = parseDeploymentParameters(JSON.stringify({ deployment: { workloads: [
      { parameters: [{ name: 'firstSwitch', type: 'enum', section: 'Controls', enumValues: ['on'], reveals: { on: ['Shared'] } }] },
      { parameters: [
        { name: 'secondSwitch', type: 'enum', section: 'Controls', enumValues: ['on'], reveals: { on: ['Shared'] } },
        { name: 'sharedField', type: 'text', section: 'Shared' },
      ] },
    ] } }))
    const groups = groupParametersBySection(combined)
    const controls = parameterRenderLayout(groups, { firstSwitch: 'on', secondSwitch: 'on' })
      .find((section) => section.title === 'Controls')!
    const nestedCount = [...controls.revealedAfter.values()].flat().filter((section) => section.title === 'Shared').length
    expect(nestedCount).toBe(1)
  })

  it.each(['', '   ', 'unknown', 'none'])('reveals no nested section for blank or non-revealing value (%s)', (value) => {
    const layout = parameterRenderLayout(sections({ default: 'proxy' }), { source: value })
    expect(layout.find((s) => s.title === 'Radio')?.revealedAfter.get('source')).toBeUndefined()
  })

  it('does not reveal a section for a reveals key outside enumValues', () => {
    const groups = sections({ reveals: { ghost: ['Radio: ESP32'] } })
    expect(parameterRenderLayout(groups, { source: 'ghost' }).find((s) => s.title === 'Radio')?.revealedAfter.get('source'))
      .toBeUndefined()
  })

  it('ignores switch keys on a non-enum parameter', () => {
    const groups = groupParametersBySection(
      parse([
        { name: 'notASwitch', type: 'text', widget: 'radio', reveals: { a: ['Gated'] } },
        { name: 'gated', type: 'text', section: 'Gated' },
      ]),
    )
    expect(groups[0].parameters[0].enumWidget).toBe('select')
    expect(groups[0].parameters[0].reveals.size).toBe(0)
    expect(titles(parameterRenderLayout(groups, { notASwitch: 'a' }))).toEqual([null, 'Gated'])
  })

  it('treats null, absent and malformed keys as no switch', () => {
    for (const overrides of [
      { widget: null, enumLabels: null, reveals: null },
      { widget: undefined, enumLabels: undefined, reveals: undefined },
      { widget: 'checkbox', enumLabels: ['Proxy'], reveals: 'Radio: proxy' },
    ]) {
      const groups = sections(overrides)
      const parameter = groups.flatMap((group) => group.parameters).find((item) => item.name === 'source')!
      expect(parameter.enumWidget).toBe('select')
      expect(parameter.reveals.size).toBe(0)
      expect(titles(parameterRenderLayout(groups, {}))).toEqual([
        null,
        'Radio',
        'Radio: proxy',
        'Radio: ESP32',
      ])
    }
  })

  it('parses all workloads for install and promotes required on duplicate names', () => {
    const parsed = parseDeploymentParameters(
      JSON.stringify({
        deployment: {
          workloads: [
            { parameters: [{ name: 'shared', type: 'text' }, { name: 'existingClaim.data', type: 'text' }] },
            { parameters: [{ name: 'shared', type: 'text', required: true }] },
          ],
        },
      }),
    )
    expect(parsed.map((parameter) => parameter.name)).toEqual(['shared', 'existingClaim.data'])
    expect(parsed[0].required).toBe(true)
  })

  it('reads number and boolean defaults as the values the form edits', () => {
    const parsed = parseDeploymentParameters(
      JSON.stringify({
        deployment: {
          workloads: [
            {
              parameters: [
                { name: 'runAsUser', type: 'integer', default: 2000 },
                { name: 'readOnly', type: 'boolean', default: false },
                { name: 'label', type: 'text', default: 'Bridge' },
                { name: 'missing', type: 'text', default: { nested: true } },
              ],
            },
          ],
        },
      }),
    )
    expect(parsed.map((parameter) => parameter.default)).toEqual(['2000', 'false', 'Bridge', null])
  })
})

function manifest(parameters: Array<{ name: string; type: string }>): string {
  return JSON.stringify({
    deployment: { schemaVersion: 1, workloads: [{ id: 'zwave', parameters }] },
  })
}

describe('resolveCurrentNodeSelector', () => {
  it('decodes a nodeSelector param `key=value` into the current placement map', () => {
    const json = manifest([
      { name: 'LOG_LEVEL', type: 'text' },
      { name: 'placement', type: 'nodeSelector' },
    ])
    const map = resolveCurrentNodeSelector(json, 'zwave', {
      LOG_LEVEL: 'info',
      placement: 'kubernetes.io/hostname=node-a',
    })
    expect(map).toEqual({ 'kubernetes.io/hostname': 'node-a' })
  })

  it('treats a bare-key nodeSelector value as presence "true" (mirrors the backend)', () => {
    const json = manifest([{ name: 'ble', type: 'nodeSelector' }])
    const map = resolveCurrentNodeSelector(json, 'zwave', { ble: 'reeve-iot.dev/ble' })
    expect(map).toEqual({ 'reeve-iot.dev/ble': 'true' })
  })

  it('ignores non-nodeSelector params even when their value looks like a label expression', () => {
    const json = manifest([{ name: 'LOG_LEVEL', type: 'text' }])
    const map = resolveCurrentNodeSelector(json, 'zwave', { LOG_LEVEL: 'a=b' })
    expect(map).toEqual({})
  })

  it('merges multiple nodeSelector params and sorts the map by label', () => {
    const json = manifest([
      { name: 'zone', type: 'nodeSelector' },
      { name: 'host', type: 'nodeSelector' },
    ])
    const map = resolveCurrentNodeSelector(json, 'zwave', {
      zone: 'topology.kubernetes.io/zone=eu',
      host: 'kubernetes.io/hostname=node-a',
    })
    expect(Object.keys(map)).toEqual(['kubernetes.io/hostname', 'topology.kubernetes.io/zone'])
    expect(map).toEqual({
      'kubernetes.io/hostname': 'node-a',
      'topology.kubernetes.io/zone': 'eu',
    })
  })

  it('returns an empty map when the manifest is absent (nothing to identify a nodeSelector param)', () => {
    const map = resolveCurrentNodeSelector(null, 'zwave', { placement: 'kubernetes.io/hostname=node-a' })
    expect(map).toEqual({})
  })

  it('ignores a nodeSelector param with a blank / absent resolved value', () => {
    const json = manifest([{ name: 'placement', type: 'nodeSelector' }])
    expect(resolveCurrentNodeSelector(json, 'zwave', { placement: '' })).toEqual({})
    expect(resolveCurrentNodeSelector(json, 'zwave', {})).toEqual({})
    expect(resolveCurrentNodeSelector(json, 'zwave', { placement: null })).toEqual({})
  })

  it('never surfaces the "***" mask sentinel as a placement label', () => {
    const json = manifest([{ name: 'placement', type: 'nodeSelector' }])
    const map = resolveCurrentNodeSelector(json, 'zwave', { placement: '***' })
    expect(map).toEqual({})
  })
})

describe('parameter sections', () => {
  function manifestWith(parameters: unknown[]): string {
    return JSON.stringify({
      deployment: { schemaVersion: 1, workloads: [{ id: 'w1', parameters }] },
    })
  }

  it('carries a trimmed section onto the parsed parameter', () => {
    const parsed = parseEditableParametersForWorkload(
      manifestWith([{ name: 'a', type: 'text', section: '  Thread radio ' }]),
      'w1',
    )

    expect(parsed[0].section).toBe('Thread radio')
  })

  it.each([
    ['absent', {}],
    ['blank', { section: '   ' }],
    ['empty', { section: '' }],
    ['non-string', { section: 7 }],
  ])('leaves section null when it is %s', (_label, extra) => {
    const parsed = parseEditableParametersForWorkload(
      manifestWith([{ name: 'a', type: 'text', ...extra }]),
      'w1',
    )

    expect(parsed[0].section).toBeNull()
  })

  it('orders sections by first appearance and puts ungrouped parameters first', () => {
    const parsed = parseEditableParametersForWorkload(
      manifestWith([
        { name: 'th1', type: 'text', section: 'Thread' },
        { name: 'loose', type: 'text' },
        { name: 'bt1', type: 'text', section: 'Bluetooth' },
        { name: 'th2', type: 'text', section: 'Thread' },
      ]),
      'w1',
    )

    const groups = groupParametersBySection(parsed)

    expect(groups.map((g) => g.title)).toEqual([null, 'Thread', 'Bluetooth'])
    expect(groups[0].parameters.map((p) => p.name)).toEqual(['loose'])
    expect(groups[1].parameters.map((p) => p.name)).toEqual(['th1', 'th2'])
    expect(groups[2].parameters.map((p) => p.name)).toEqual(['bt1'])
  })

  it('omits the unlabelled group entirely when every parameter declares a section', () => {
    const parsed = parseEditableParametersForWorkload(
      manifestWith([
        { name: 'a', type: 'text', section: 'Thread' },
        { name: 'b', type: 'text', section: 'Bluetooth' },
      ]),
      'w1',
    )

    const groups = groupParametersBySection(parsed)

    expect(groups.map((g) => g.title)).toEqual(['Thread', 'Bluetooth'])
  })

  it('keeps parameter object identity so reference checks survive regrouping', () => {
    const parsed = parseEditableParametersForWorkload(
      manifestWith([{ name: 'a', type: 'text', section: 'Thread' }]),
      'w1',
    )

    expect(groupParametersBySection(parsed)[0].parameters[0]).toBe(parsed[0])
  })

  it('slugifies a title with no alphanumerics to a usable fragment', () => {
    expect(sectionSlug('—')).toBe('section')
  })

  it('merges trim-equal titles but not case-different ones', () => {
    const parsed = parseEditableParametersForWorkload(
      manifestWith([
        { name: 'a', type: 'text', section: 'Thread' },
        { name: 'b', type: 'text', section: ' Thread ' },
        { name: 'c', type: 'text', section: 'thread' },
      ]),
      'w1',
    )

    expect(groupParametersBySection(parsed).map((g) => g.title)).toEqual(['Thread', 'thread'])
  })

  it('returns one unlabelled group when nothing declares a section', () => {
    const parsed = parseEditableParametersForWorkload(
      manifestWith([
        { name: 'a', type: 'text' },
        { name: 'b', type: 'text' },
      ]),
      'w1',
    )

    const groups = groupParametersBySection(parsed)

    expect(groups).toHaveLength(1)
    expect(groups[0].title).toBeNull()
    expect(groups[0].parameters.map((p) => p.name)).toEqual(['a', 'b'])
  })

  it('returns no groups for an empty parameter list', () => {
    expect(groupParametersBySection([])).toEqual([])
  })

  it('slugifies a section title for a test id', () => {
    expect(sectionSlug('Thread radio (RCP)')).toBe('thread-radio-rcp')
  })

  function reservedDescriptor(
    over: Partial<WorkloadReservedParameterDescriptor> & { name: string; type: string },
  ): WorkloadReservedParameterDescriptor {
    return {
      enumValues: null,
      default: null,
      hint: null,
      applicableModes: null,
      providerApplicable: true,
      renderable: true,
      ...over,
    }
  }

  it('files a synthesized network control under the Reeve-owned Network section', () => {
    const { rendered } = mergeReservedParameters(
      [],
      [reservedDescriptor({ name: 'network.mode', type: 'enum', enumValues: ['cluster', 'hostNetwork'] })],
    )

    expect(rendered[0].section).toBe(RESERVED_NETWORK_SECTION)
  })

  it('leaves a non-network reserved control ungrouped', () => {
    const { rendered } = mergeReservedParameters([], [reservedDescriptor({ name: 'dbusHostPath', type: 'hostPath' })])

    expect(rendered[0].section).toBeNull()
  })

  it('hides a declared reserved parameter when its selected provider cannot apply it', () => {
    const declared = parseEditableParametersForWorkload(
      manifestWith([{ name: 'security.userNamespace', type: 'boolean', hint: 'author hint' }]),
      'w1',
    )

    const { rendered } = mergeReservedParameters(declared, [
      reservedDescriptor({ name: 'security.userNamespace', type: 'boolean', providerApplicable: false, renderable: false }),
    ])

    expect(rendered.map((parameter) => parameter.name)).not.toContain('security.userNamespace')
  })

  it('files a synthesized security control under the Security section', () => {
    const { rendered } = mergeReservedParameters(
      [],
      [reservedDescriptor({ name: 'security.userNamespace', type: 'boolean' })],
    )

    expect(rendered[0].section).toBe(RESERVED_SECURITY_SECTION)
  })

  it("lets an author's own section win on a declared reserved-name override", () => {
    const declared = parseEditableParametersForWorkload(
      manifestWith([{ name: 'network.mode', type: 'enum', section: 'Connectivity' }]),
      'w1',
    )

    const { rendered } = mergeReservedParameters(declared, [
      reservedDescriptor({ name: 'network.mode', type: 'enum', enumValues: ['cluster'] }),
    ])

    expect(rendered[0].section).toBe('Connectivity')
  })

  it('renders the Network section last, after the author sections', () => {
    const declared = parseEditableParametersForWorkload(
      manifestWith([
        { name: 'radio', type: 'text', section: 'Thread radio' },
        { name: 'loose', type: 'text' },
      ]),
      'w1',
    )

    const { rendered } = mergeReservedParameters(declared, [
      reservedDescriptor({ name: 'network.mode', type: 'enum', enumValues: ['cluster'] }),
    ])

    expect(groupParametersBySection(rendered).map((g) => g.title)).toEqual([
      null,
      'Thread radio',
      RESERVED_NETWORK_SECTION,
    ])
  })
})
