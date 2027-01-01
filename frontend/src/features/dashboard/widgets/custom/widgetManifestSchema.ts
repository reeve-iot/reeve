import { z } from 'zod';

export const widgetManifestSchema = z.object({
  id: z.string(),
  version: z.string(),
  displayName: z.string(),
  description: z.string().optional(),
  category: z.string().optional(),
  entry: z.string().optional(),
  configSchema: z.any().optional(),
  dataBindings: z.array(z.object({
    name: z.string(),
    type: z.enum(['Device', 'DeviceList', 'Room', 'UtilityMeter', 'Scene', 'Number', 'String']),
    required: z.boolean().default(false),
    capability: z.string().optional(),
  })).default([]),
  capabilities: z.array(z.string()).default([]),
  minBackendVersion: z.string().optional(),
  minSdkVersion: z.string().optional(),
  icon: z.string().optional(),
});

export type WidgetManifest = z.infer<typeof widgetManifestSchema>;
