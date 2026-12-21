import { z } from 'zod'
import { canonicalStateMapSchema, capabilityAvailabilityDescriptorSchema } from './capabilityAvailability'
import { deviceStateSchema, unmappedPropertyResponseSchema } from './deviceContracts'
import {
  typedDeviceDetailSchema as typedDeviceDetailWireSchema,
  typedDeviceSummarySchema as typedDeviceSummaryWireSchema,
} from './generated/devices'

const canonicalModelShape = {
  unmappedProperties: z.array(unmappedPropertyResponseSchema),
  availabilityDescriptor: capabilityAvailabilityDescriptorSchema.nullable().optional(),
  canonicalState: canonicalStateMapSchema.nullable().optional(),
}

export const baseTypedDeviceSchema = typedDeviceSummaryWireSchema.extend(canonicalModelShape)

export const typedSwitchDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Switch'),
})

export const typedLightDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Light'),
})

export const typedOutletDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Outlet'),
})

export const typedSensorDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Sensor'),
})

export const typedClimateDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Climate'),
})

export const typedCoordinatorDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Coordinator'),
})

export const typedCoverDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Cover'),
})

export const typedLockDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Lock'),
})

export const typedFanDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Fan'),
})

export const typedSmokeCoDetectorDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('SmokeCoDetector'),
})

export const typedGasDetectorDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('GasDetector'),
})

export const typedValveDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Valve'),
})

export const typedSirenDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Siren'),
})

export const typedHumidifierDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Humidifier'),
})

export const typedWaterHeaterDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('WaterHeater'),
})

export const typedVacuumDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Vacuum'),
})

export const typedMediaPlayerDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('MediaPlayer'),
})

export const typedAlarmControlPanelDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('AlarmControlPanel'),
})

export const typedSceneControllerDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('SceneController'),
})

export const typedCameraDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Camera'),
})

export const typedChimeDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Chime'),
})

export const typedApplianceDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Appliance'),
})

export const typedAirPurifierDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('AirPurifier'),
})

export const typedEvChargerDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('EvCharger'),
})

export const typedUnknownDeviceSchema = baseTypedDeviceSchema.extend({
  deviceType: z.literal('Unknown'),
})

export const typedDeviceSummarySchema = z.union([
  z.discriminatedUnion('deviceType', [
    typedSwitchDeviceSchema,
    typedLightDeviceSchema,
    typedOutletDeviceSchema,
    typedSensorDeviceSchema,
    typedClimateDeviceSchema,
    typedCoordinatorDeviceSchema,
    typedCoverDeviceSchema,
    typedLockDeviceSchema,
    typedFanDeviceSchema,
    typedSmokeCoDetectorDeviceSchema,
    typedGasDetectorDeviceSchema,
    typedValveDeviceSchema,
    typedSirenDeviceSchema,
    typedHumidifierDeviceSchema,
    typedWaterHeaterDeviceSchema,
    typedVacuumDeviceSchema,
    typedMediaPlayerDeviceSchema,
    typedAlarmControlPanelDeviceSchema,
    typedSceneControllerDeviceSchema,
    typedCameraDeviceSchema,
    typedChimeDeviceSchema,
    typedApplianceDeviceSchema,
    typedAirPurifierDeviceSchema,
    typedEvChargerDeviceSchema,
    typedUnknownDeviceSchema,
  ]),
  baseTypedDeviceSchema,
])

export const baseTypedDeviceDetailSchema = typedDeviceDetailWireSchema.extend({
  ...canonicalModelShape,
  state: deviceStateSchema.nullable(),
})

export const typedSwitchDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Switch'),
})

export const typedLightDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Light'),
})

export const typedOutletDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Outlet'),
})

export const typedSensorDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Sensor'),
})

export const typedClimateDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Climate'),
})

export const typedCoordinatorDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Coordinator'),
})

export const typedCoverDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Cover'),
})

export const typedLockDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Lock'),
})

export const typedFanDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Fan'),
})

export const typedSmokeCoDetectorDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('SmokeCoDetector'),
})

export const typedGasDetectorDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('GasDetector'),
})

export const typedValveDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Valve'),
})

export const typedSirenDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Siren'),
})

export const typedHumidifierDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Humidifier'),
})

export const typedWaterHeaterDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('WaterHeater'),
})

export const typedVacuumDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Vacuum'),
})

export const typedMediaPlayerDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('MediaPlayer'),
})

export const typedAlarmControlPanelDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('AlarmControlPanel'),
})

export const typedSceneControllerDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('SceneController'),
})

export const typedCameraDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Camera'),
})

export const typedChimeDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Chime'),
})

export const typedApplianceDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Appliance'),
})

export const typedAirPurifierDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('AirPurifier'),
})

export const typedEvChargerDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('EvCharger'),
})

export const typedUnknownDeviceDetailSchema = baseTypedDeviceDetailSchema.extend({
  deviceType: z.literal('Unknown'),
})

export const typedDeviceDetailSchema = z.union([
  z.discriminatedUnion('deviceType', [
    typedSwitchDeviceDetailSchema,
    typedLightDeviceDetailSchema,
    typedOutletDeviceDetailSchema,
    typedSensorDeviceDetailSchema,
    typedClimateDeviceDetailSchema,
    typedCoordinatorDeviceDetailSchema,
    typedCoverDeviceDetailSchema,
    typedLockDeviceDetailSchema,
    typedFanDeviceDetailSchema,
    typedSmokeCoDetectorDeviceDetailSchema,
    typedGasDetectorDeviceDetailSchema,
    typedValveDeviceDetailSchema,
    typedSirenDeviceDetailSchema,
    typedHumidifierDeviceDetailSchema,
    typedWaterHeaterDeviceDetailSchema,
    typedVacuumDeviceDetailSchema,
    typedMediaPlayerDeviceDetailSchema,
    typedAlarmControlPanelDeviceDetailSchema,
    typedSceneControllerDeviceDetailSchema,
    typedCameraDeviceDetailSchema,
    typedChimeDeviceDetailSchema,
    typedApplianceDeviceDetailSchema,
    typedAirPurifierDeviceDetailSchema,
    typedEvChargerDeviceDetailSchema,
    typedUnknownDeviceDetailSchema,
  ]),
  baseTypedDeviceDetailSchema,
])

export type BaseTypedDevice = z.infer<typeof baseTypedDeviceSchema>
export type TypedSwitchDevice = z.infer<typeof typedSwitchDeviceSchema>
export type TypedLightDevice = z.infer<typeof typedLightDeviceSchema>
export type TypedOutletDevice = z.infer<typeof typedOutletDeviceSchema>
export type TypedSensorDevice = z.infer<typeof typedSensorDeviceSchema>
export type TypedClimateDevice = z.infer<typeof typedClimateDeviceSchema>
export type TypedCoordinatorDevice = z.infer<typeof typedCoordinatorDeviceSchema>
export type TypedCoverDevice = z.infer<typeof typedCoverDeviceSchema>
export type TypedLockDevice = z.infer<typeof typedLockDeviceSchema>
export type TypedFanDevice = z.infer<typeof typedFanDeviceSchema>
export type TypedSmokeCoDetectorDevice = z.infer<typeof typedSmokeCoDetectorDeviceSchema>
export type TypedGasDetectorDevice = z.infer<typeof typedGasDetectorDeviceSchema>
export type TypedValveDevice = z.infer<typeof typedValveDeviceSchema>
export type TypedSirenDevice = z.infer<typeof typedSirenDeviceSchema>
export type TypedHumidifierDevice = z.infer<typeof typedHumidifierDeviceSchema>
export type TypedWaterHeaterDevice = z.infer<typeof typedWaterHeaterDeviceSchema>
export type TypedVacuumDevice = z.infer<typeof typedVacuumDeviceSchema>
export type TypedMediaPlayerDevice = z.infer<typeof typedMediaPlayerDeviceSchema>
export type TypedAlarmControlPanelDevice = z.infer<typeof typedAlarmControlPanelDeviceSchema>
export type TypedSceneControllerDevice = z.infer<typeof typedSceneControllerDeviceSchema>
export type TypedCameraDevice = z.infer<typeof typedCameraDeviceSchema>
export type TypedChimeDevice = z.infer<typeof typedChimeDeviceSchema>
export type TypedApplianceDevice = z.infer<typeof typedApplianceDeviceSchema>
export type TypedAirPurifierDevice = z.infer<typeof typedAirPurifierDeviceSchema>
export type TypedEvChargerDevice = z.infer<typeof typedEvChargerDeviceSchema>
export type TypedUnknownDevice = z.infer<typeof typedUnknownDeviceSchema>
export type TypedDeviceSummary = z.infer<typeof typedDeviceSummarySchema>

export type BaseTypedDeviceDetail = z.infer<typeof baseTypedDeviceDetailSchema>
export type TypedSwitchDeviceDetail = z.infer<typeof typedSwitchDeviceDetailSchema>
export type TypedLightDeviceDetail = z.infer<typeof typedLightDeviceDetailSchema>
export type TypedOutletDeviceDetail = z.infer<typeof typedOutletDeviceDetailSchema>
export type TypedSensorDeviceDetail = z.infer<typeof typedSensorDeviceDetailSchema>
export type TypedClimateDeviceDetail = z.infer<typeof typedClimateDeviceDetailSchema>
export type TypedCoordinatorDeviceDetail = z.infer<typeof typedCoordinatorDeviceDetailSchema>
export type TypedCoverDeviceDetail = z.infer<typeof typedCoverDeviceDetailSchema>
export type TypedLockDeviceDetail = z.infer<typeof typedLockDeviceDetailSchema>
export type TypedFanDeviceDetail = z.infer<typeof typedFanDeviceDetailSchema>
export type TypedSmokeCoDetectorDeviceDetail = z.infer<typeof typedSmokeCoDetectorDeviceDetailSchema>
export type TypedGasDetectorDeviceDetail = z.infer<typeof typedGasDetectorDeviceDetailSchema>
export type TypedValveDeviceDetail = z.infer<typeof typedValveDeviceDetailSchema>
export type TypedSirenDeviceDetail = z.infer<typeof typedSirenDeviceDetailSchema>
export type TypedHumidifierDeviceDetail = z.infer<typeof typedHumidifierDeviceDetailSchema>
export type TypedWaterHeaterDeviceDetail = z.infer<typeof typedWaterHeaterDeviceDetailSchema>
export type TypedVacuumDeviceDetail = z.infer<typeof typedVacuumDeviceDetailSchema>
export type TypedMediaPlayerDeviceDetail = z.infer<typeof typedMediaPlayerDeviceDetailSchema>
export type TypedAlarmControlPanelDeviceDetail = z.infer<typeof typedAlarmControlPanelDeviceDetailSchema>
export type TypedSceneControllerDeviceDetail = z.infer<typeof typedSceneControllerDeviceDetailSchema>
export type TypedCameraDeviceDetail = z.infer<typeof typedCameraDeviceDetailSchema>
export type TypedChimeDeviceDetail = z.infer<typeof typedChimeDeviceDetailSchema>
export type TypedApplianceDeviceDetail = z.infer<typeof typedApplianceDeviceDetailSchema>
export type TypedAirPurifierDeviceDetail = z.infer<typeof typedAirPurifierDeviceDetailSchema>
export type TypedEvChargerDeviceDetail = z.infer<typeof typedEvChargerDeviceDetailSchema>
export type TypedUnknownDeviceDetail = z.infer<typeof typedUnknownDeviceDetailSchema>
export type TypedDeviceDetail = z.infer<typeof typedDeviceDetailSchema>
