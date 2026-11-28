import { z } from 'zod'
import { canonicalStateMapSchema, capabilityAvailabilityDescriptorSchema } from './capabilityAvailability'
import { deviceStateSchema, unmappedPropertyResponseSchema } from './deviceContracts'
import {
  physicalDeviceDetailResponseSchema as physicalDeviceDetailResponseWireSchema,
  physicalDeviceSummaryResponseSchema as physicalDeviceSummaryResponseWireSchema,
} from './generated/devices'

const canonicalModelShape = {
  availabilityDescriptor: capabilityAvailabilityDescriptorSchema.nullable().optional(),
  canonicalState: canonicalStateMapSchema.nullable().optional(),
}

export const physicalDeviceSummaryResponseSchema = physicalDeviceSummaryResponseWireSchema.extend(canonicalModelShape)
export type PhysicalDeviceSummaryResponse = z.infer<typeof physicalDeviceSummaryResponseSchema>

export const physicalDeviceDetailResponseSchema = physicalDeviceDetailResponseWireSchema.extend({
  ...canonicalModelShape,
  state: deviceStateSchema.nullable().optional(),
  unmappedProperties: z.array(unmappedPropertyResponseSchema),
})
export type PhysicalDeviceDetailResponse = z.infer<typeof physicalDeviceDetailResponseSchema>
