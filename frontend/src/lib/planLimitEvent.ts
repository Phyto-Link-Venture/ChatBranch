/**
 * The plan-limit signal, kept free of imports so lib/auth can raise it: an API
 * call refused with 402 `code: "plan_limit"` (see lib/planLimits.ts) becomes a
 * window event the shell's PlanLimitDialog turns into an upgrade prompt.
 */

export interface PlanLimitError {
  detail: string
  code: 'plan_limit'
  limit: {
    kind: 'channel' | 'channels' | 'staff' | 'branches' | 'ai_replies' | 'feature'
    channel: string | null
    feature: string | null
    max: number
    used: number
    plan: string | null
    plan_label: string | null
    source: string
    entity_id: number
    entity: string
  }
}

/** Is this an API error body that a plan limit refused? */
export function isPlanLimit(body: unknown): body is PlanLimitError {
  return !!body && typeof body === 'object' && (body as { code?: unknown }).code === 'plan_limit'
}

/** The event the shell listens to for the upgrade prompt. */
export const PLAN_LIMIT_EVENT = 'chatbranch:plan-limit'

/** Tell the shell a plan limit refused something (shows the upgrade prompt once). */
export function announcePlanLimit(body: PlanLimitError) {
  if (typeof window === 'undefined') return
  window.dispatchEvent(new CustomEvent<PlanLimitError>(PLAN_LIMIT_EVENT, { detail: body }))
}
