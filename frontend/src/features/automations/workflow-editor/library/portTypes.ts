import { z } from 'zod'
import { queryOptions } from '@tanstack/react-query'
import { createPortTypeRegistry } from '@reeve-iot/workflow-core'
import type { PortTypeRegistry } from '@reeve-iot/workflow-core'
import { readPortTypeConstructors, readPortTypeVocabulary } from '@reeve-iot/workflow-adapters'
import { portTypeVocabularyResponseSchema } from '../../../../contracts/generated/automations'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'

export function readServedPortTypes(body: unknown): PortTypeRegistry {
  const parsed = portTypeVocabularyResponseSchema.safeParse(body)
  if (!parsed.success) {
    throw new Error(`The server's port-type vocabulary is malformed: ${z.prettifyError(parsed.error)}`)
  }
  return createPortTypeRegistry(readPortTypeVocabulary(parsed.data), readPortTypeConstructors(parsed.data), {
    secretCodec: parsed.data.secretCodec,
  })
}

export const portTypeVocabularyQuery = queryOptions({
  queryKey: queryKeys.workflowPortTypes,
  queryFn: async ({ signal }) => readServedPortTypes(await apiClient.workflows.portTypes(signal)),
  staleTime: Infinity,
  gcTime: Infinity,
  retry: false,
})

declare module '@reeve-iot/workflow-core' {
  interface PortTypeVocabulary {
    Device: true
    SwitchDevice: true
    LightDevice: true
    OutletDevice: true
    SensorDevice: true
    ClimateDevice: true
    CoverDevice: true
    LockDevice: true
    FanDevice: true
    SmokeCoDetectorDevice: true
    GasDetectorDevice: true
    ValveDevice: true
    CoordinatorDevice: true
    SirenDevice: true
    HumidifierDevice: true
    WaterHeaterDevice: true
    VacuumDevice: true
    SceneControllerDevice: true
    MediaPlayerDevice: true
    AlarmControlPanelDevice: true
    CameraDevice: true
    ChimeDevice: true
    ApplianceDevice: true
    AirPurifierDevice: true
    EvChargerDevice: true
    OutletChannel: true
    SwitchChannel: true
    Room: true
    Scene: true
    'Property<Boolean>': true
    'Property<Number>': true
    'Property<String>': true
    'Property<Collection<String>>': true
  }
}
