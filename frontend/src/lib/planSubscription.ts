/**
 * Monthly plans bought online (Stripe subscriptions) — see
 * backend-csharp/src/ChatBranch.Api/Endpoints/PlanSubscriptionEndpoints.cs.
 *
 *   GET  /api/billing/plan            the plans for sale + per company: plan, open checkout, receipts
 *   POST /api/billing/plan/checkout   open a Stripe Checkout for one plan → { url }
 *   POST /api/billing/plan/cancel     stop renewing at the end of the paid month
 *   POST /api/billing/plan/resume     keep renewing
 *   POST /api/billing/plan/refresh    re-read from Stripe (after coming back from the checkout)
 *
 * A plan starts when Stripe confirms the payment — never because the browser came back.
 */

import { aiApi } from '@/lib/aiMonitor'

export interface PlanOffer {
  slug: string
  label: string
  price: number
  currency: string
  limits_summary: string
}

export type PlanStatus = 'created' | 'active' | 'past_due' | 'ended' | 'expired' | 'failed'

export interface PlanRow {
  id: number
  plan: string
  plan_label: string
  status: PlanStatus
  stripe_status: string
  detail: string
  mode: 'test' | 'live'
  price: number
  currency: string
  cancel_at_period_end: boolean
  current_period_end: string | null
  checkout_url: string
  started_at: string | null
  ended_at: string | null
  created_at: string
}

export interface PlanInvoiceRow {
  id: number
  number: string
  status: 'paid' | 'open' | 'failed' | 'void' | 'uncollectible' | string
  amount: number
  currency: string
  hosted_url: string
  pdf_url: string
  period_start: string | null
  period_end: string | null
  paid_at: string | null
}

export interface PlanCompany {
  id: number
  name: string
  slug: string
  current: PlanRow | null
  pending: PlanRow | null
  history: PlanRow[]
  invoices: PlanInvoiceRow[]
}

export interface PlanPayload {
  ready: boolean
  reason: string | null
  mode: 'test' | 'live'
  currency: string
  plans: PlanOffer[]
  companies: PlanCompany[]
  note: string
}

export const getPlans = (company?: string) =>
  aiApi<PlanPayload>(`billing/plan${company ? `?company=${encodeURIComponent(company)}` : ''}`)

export const startPlanCheckout = (body: { company: string; plan: string; success_url: string; cancel_url: string }) =>
  aiApi<{ ok: boolean; replayed: boolean; url: string; subscription: PlanRow }>('billing/plan/checkout', {
    method: 'POST',
    body: JSON.stringify(body),
  })

export const cancelPlan = (company: string) =>
  aiApi<{ ok: boolean; subscription: PlanRow }>('billing/plan/cancel', { method: 'POST', body: JSON.stringify({ company }) })

export const resumePlan = (company: string) =>
  aiApi<{ ok: boolean; subscription: PlanRow }>('billing/plan/resume', { method: 'POST', body: JSON.stringify({ company }) })

export const refreshPlans = (company?: string) =>
  aiApi<{ ok: boolean; refreshed: number }>('billing/plan/refresh', {
    method: 'POST',
    body: JSON.stringify(company ? { company } : {}),
  })
