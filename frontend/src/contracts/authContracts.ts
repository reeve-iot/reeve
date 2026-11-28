import { z } from 'zod'
import { loginResponseSchema, oidcCallbackSessionSchema, oidcNativeRedirectResponseSchema } from './generated/identity'

const oidcCallbackTwoFactorSchema = z.object({
  requires2Fa: z.literal(true),
  challengeToken: z.string(),
  user: z.null().optional(),
  availableMethods: loginResponseSchema.shape.availableMethods,
})

const oidcCallbackSessionBodySchema = oidcCallbackSessionSchema
  .pick({ user: true, userLinked: true, userCreated: true })
  .extend({ requires2Fa: z.literal(false).optional() })

export const oidcCallbackResponseSchema = z.union([
  oidcNativeRedirectResponseSchema,
  oidcCallbackTwoFactorSchema,
  oidcCallbackSessionBodySchema,
])

export type OidcCallbackResponse = z.infer<typeof oidcCallbackResponseSchema>
