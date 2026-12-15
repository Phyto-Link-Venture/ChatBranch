/**
 * Plan limits, as the API serves them (GET /api/plan/usage, GET/PUT
 * /api/billing/plan-limits, and `limits` on POST /api/billing/ai/price-books —
 * see backend-csharp/src/ChatBranch.Data/Ai/PlanLimits.cs).
 *
 * A plan can carry limits: channels (in total and per kind), staff logins,
 * branches, AI replies a month and the features it includes. A plan without
 * limits — or no plan — is billed by usage with nothing capped. The server
 * refuses anything over a limit with HTTP 402 `code: "plan_limit"`; the shell's
 * PlanLimitDialog turns that into an upgrade prompt.
 */

import { aiApi } from '@/lib/aiMonitor'

export const PLAN_FEATURES = ['bookings', 'journeys', 'voice_calls', 'api'] as const
export type PlanFeature = (typeof PLAN_FEATURES)[number]

/** The channel kinds a plan can count, most common first. */
export const PLAN_CHANNEL_KINDS = [
  'whatsapp', 'website', 'instagram', 'facebook', 'email', 'telegram',
  'line', 'viber', 'sms', 'wechat', 'tiktok', 'douyin', 'zalo',
] as const

/** What a plan lets a company use. A missing / null number = no limit. */
export interface PlanLimits {
  channels?: number | null
  per_channel?: Record<string, number>
  other_channels?: number | null
  staff?: number | null
  branches?: number | null
  ai_replies?: number | null
  bookings?: boolean
  journeys?: boolean
  voice_calls?: boolean
  api?: boolean
}

export interface PlanUsagePoint {
  at_entity_id: number
  at_entity: string
  source: 'plan' | 'override' | 'org_default_plan'
  plan: string | null
  plan_label: string | null
  limits: Required<Pick<PlanLimits, PlanFeature>> & PlanLimits
  summary: string
  used: {
    channels: number
    per_channel: Record<string, number>
    staff: number
    branches: number
    ai_replies: number
  }
}

export interface PlanUsage {
  entity_id: number | null
  entity?: string
  limited: boolean
  plans: PlanUsagePoint[]
  month?: string
  note?: string
}

export type { PlanLimitError } from '@/lib/planLimitEvent'

/**
 * Starting points for the plan editor: the limits agreed for Starter, Growth and
 * Pro. Prices are set on the plan itself (they are not part of the preset).
 */
export const PLAN_PRESETS: Record<'starter' | 'growth' | 'pro', PlanLimits> = {
  starter: {
    channels: 1, staff: 2, branches: 0, ai_replies: 280,
    bookings: false, journeys: false, voice_calls: false, api: false,
  },
  growth: {
    channels: 3, staff: 5, branches: 0, ai_replies: 1500,
    bookings: true, journeys: true, voice_calls: false, api: true,
  },
  pro: {
    channels: 10, staff: 10, ai_replies: 4500,
    bookings: true, journeys: true, voice_calls: true, api: true,
  },
}

export const planLimits = {
  usage: (entity?: string | number | null) =>
    aiApi<PlanUsage>(`plan/usage${entity != null && entity !== '' ? `?entity=${encodeURIComponent(String(entity))}` : ''}`),
  setOverride: (entity: string | number, limits: PlanLimits | null, clear = false) =>
    aiApi<{ ok: boolean; usage?: PlanUsage }>(`billing/plan-limits/${encodeURIComponent(String(entity))}`, {
      method: 'PUT',
      body: JSON.stringify(clear ? { clear: true } : { limits: limits ?? {} }),
    }),
}

export { isPlanLimit, announcePlanLimit, PLAN_LIMIT_EVENT } from '@/lib/planLimitEvent'
