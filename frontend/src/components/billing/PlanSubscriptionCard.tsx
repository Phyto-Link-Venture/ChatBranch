'use client'

/**
 * Monthly plan — the first card on /billing (GET/POST /api/billing/plan…,
 * billing.topup or billing.manage). A company admin picks Starter / Growth / Pro,
 * pays on Stripe's own page, and comes back here; the plan starts when Stripe
 * confirms the payment (webhook, or the refresh this card asks for on return).
 *
 * `?choose=<plan>` (from self sign-up) highlights the plan picked on the website;
 * `?plan_checkout=success|cancel` is where Stripe sends the buyer back.
 */

import { useCallback, useEffect, useRef, useState } from 'react'
import { CheckCircle2, CreditCard, ExternalLink, Loader2, Sparkles } from 'lucide-react'
import { Button } from '@/components/ui/Button'
import { Card, CardTitle } from '@/components/ui/Card'
import { Select } from '@/components/ui/Select'
import { ApiError } from '@/lib/aiMonitor'
import { absoluteUrl } from '@/lib/apiBase'
import {
  type PlanCompany,
  type PlanPayload,
  cancelPlan,
  getPlans,
  refreshPlans,
  resumePlan,
  startPlanCheckout,
} from '@/lib/planSubscription'
import { type MessageKey, useFormat, useT } from '@/i18n'

const INVOICE_STATUS: Record<string, MessageKey> = {
  paid: 'billing.plan.invoiceStatus.paid',
  open: 'billing.plan.invoiceStatus.open',
  failed: 'billing.plan.invoiceStatus.failed',
  void: 'billing.plan.invoiceStatus.void',
  uncollectible: 'billing.plan.invoiceStatus.uncollectible',
}

type Returned = 'success' | 'cancel' | null

export function PlanSubscriptionCard() {
  const t = useT()
  const f = useFormat()
  const [data, setData] = useState<PlanPayload | null>(null)
  const [hidden, setHidden] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [company, setCompany] = useState('')
  const [chosen, setChosen] = useState('')
  const [returned, setReturned] = useState<Returned>(null)
  const [confirmCancel, setConfirmCancel] = useState(false)
  const polled = useRef(false)

  const load = useCallback(async () => {
    try {
      const d = await getPlans()
      setData(d)
      setCompany((cur) => cur || (d.companies[0] ? d.companies[0].slug || String(d.companies[0].id) : ''))
      setError(null)
      return d
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) setHidden(true)
      else setError(e instanceof Error ? e.message : String(e))
      return null
    }
  }, [])

  // read the return / chosen-plan parameters once, after mount
  useEffect(() => {
    const q = new URLSearchParams(window.location.search)
    setChosen((q.get('choose') ?? '').trim().toLowerCase())
    const r = q.get('plan_checkout')
    setReturned(r === 'success' || r === 'cancel' ? r : null)
  }, [])

  useEffect(() => {
    void load()
  }, [load])

  // back from Stripe: ask the server to read Stripe now, then watch for the plan to start
  useEffect(() => {
    if (returned !== 'success' || polled.current) return
    polled.current = true
    let stop = false
    void (async () => {
      for (let i = 0; i < 10 && !stop; i++) {
        try {
          await refreshPlans()
        } catch {
          /* the webhook may still land */
        }
        const d = await load()
        if (d?.companies.some((c) => c.current && c.current.status === 'active')) break
        await new Promise((r) => setTimeout(r, 3000))
      }
    })()
    return () => {
      stop = true
    }
  }, [returned, load])

  if (hidden) return null

  const picked: PlanCompany | undefined =
    data?.companies.find((c) => (c.slug || String(c.id)) === company) ?? data?.companies[0]
  const current = picked?.current ?? null
  const money = (n: number, c?: string) => f.currency(n, c || data?.currency || 'MYR')

  const buy = async (plan: string) => {
    if (!picked) return
    setBusy(plan)
    setError(null)
    try {
      const res = await startPlanCheckout({
        company: picked.slug || String(picked.id),
        plan,
        success_url: absoluteUrl('/billing?plan_checkout=success'),
        cancel_url: absoluteUrl('/billing?plan_checkout=cancel'),
      })
      window.location.assign(res.url)
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
      setBusy(null)
    }
  }

  const stopOrKeep = async (cancel: boolean) => {
    if (!picked) return
    setBusy(cancel ? 'cancel' : 'resume')
    setError(null)
    try {
      if (cancel) await cancelPlan(picked.slug || String(picked.id))
      else await resumePlan(picked.slug || String(picked.id))
      setConfirmCancel(false)
      await load()
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    } finally {
      setBusy(null)
    }
  }

  const chosenOffer = data?.plans.find((p) => p.slug === chosen)

  return (
    <Card className="p-5 print:hidden" data-tour="billing-plan">
      <CardTitle
        right={
          data?.mode === 'test' ? (
            <span className="rounded-full bg-amber-400/15 px-2 py-0.5 text-[11px] font-semibold text-[var(--amber-ink)]">
              {t('billing.plan.testMode')}
            </span>
          ) : undefined
        }
      >
        <span className="inline-flex items-center gap-2">
          <Sparkles size={15} aria-hidden /> {t('billing.plan.title')}
        </span>
      </CardTitle>
      <p className="mt-1 text-[12.5px] text-text-muted">{t('billing.plan.help')}</p>

      {returned === 'success' && (
        <p role="status" className="mt-3 rounded-lg bg-fill-subtle px-3 py-2 text-[12.5px] text-text-high">
          {current?.status === 'active'
            ? t('billing.plan.returned.active', { plan: current.plan_label })
            : t('billing.plan.returned.success')}
        </p>
      )}
      {returned === 'cancel' && (
        <p role="status" className="mt-3 rounded-lg bg-fill-subtle px-3 py-2 text-[12.5px] text-text-mid">
          {t('billing.plan.returned.cancel')}
        </p>
      )}
      {chosenOffer && !current && returned !== 'success' && (
        <p className="mt-3 rounded-lg bg-brand-400/10 px-3 py-2 text-[12.5px] text-text-high">
          {t('billing.plan.chosen', { plan: chosenOffer.label })}
        </p>
      )}

      {!data && !error && (
        <div className="mt-3 flex items-center gap-2 text-[13px] text-text-muted">
          <Loader2 size={14} className="animate-spin" aria-hidden /> {t('common.status.loading')}
        </div>
      )}

      {data && !data.ready && (
        <p className="mt-3 rounded-lg bg-fill-subtle px-3 py-2 text-[12.5px] text-text-mid">
          {t('billing.plan.notReady', { reason: data.reason ?? '' })}
        </p>
      )}

      {data && data.companies.length > 1 && (
        <label className="mt-4 block max-w-sm">
          <span className="mb-1 block text-[12px] font-semibold text-text-high">{t('billing.plan.company')}</span>
          <Select
            value={company}
            onChange={(v) => {
              setCompany(v)
              setConfirmCancel(false)
            }}
            options={data.companies.map((c) => ({
              value: c.slug || String(c.id),
              label: c.name,
              hint: c.current ? c.current.plan_label : undefined,
            }))}
            size="md"
            ariaLabel={t('billing.plan.company')}
            placeholder={t('billing.plan.pickCompany')}
          />
        </label>
      )}

      {picked && (
        <div className="mt-4 rounded-xl border border-line px-4 py-3">
          <div className="eyebrow">{t('billing.plan.current')}</div>
          {current ? (
            <>
              <p className="mt-1 text-[15px] font-semibold text-text-heading">
                {current.plan_label}{' '}
                <span className="text-[13px] font-normal text-text-muted">
                  · {t('billing.plan.perMonth', { price: money(current.price, current.currency) })}
                </span>
              </p>
              {current.status === 'past_due' ? (
                <p className="mt-1 text-[12.5px] text-[var(--red-ink)]">{t('billing.plan.pastDue')}</p>
              ) : current.cancel_at_period_end ? (
                <p className="mt-1 text-[12.5px] text-[var(--amber-ink)]">
                  {current.current_period_end
                    ? t('billing.plan.endsOn', { date: f.date(current.current_period_end) })
                    : t('billing.plan.endsSoon')}
                </p>
              ) : current.current_period_end ? (
                <p className="mt-1 text-[12.5px] text-text-mid">
                  {t('billing.plan.renews', { date: f.date(current.current_period_end) })}
                </p>
              ) : null}
              <div className="mt-2 flex flex-wrap items-center gap-2">
                {current.cancel_at_period_end ? (
                  <Button size="sm" onClick={() => stopOrKeep(false)} disabled={busy !== null}>
                    {busy === 'resume' && <Loader2 size={13} className="animate-spin" aria-hidden />}
                    {t('billing.plan.resume')}
                  </Button>
                ) : confirmCancel ? (
                  <>
                    <span className="text-[12.5px] text-text-high">
                      {current.current_period_end
                        ? t('billing.plan.cancelConfirm', { plan: current.plan_label, date: f.date(current.current_period_end) })
                        : t('billing.plan.cancelConfirmNoDate', { plan: current.plan_label })}
                    </span>
                    <Button size="sm" variant="danger" onClick={() => stopOrKeep(true)} disabled={busy !== null}>
                      {busy === 'cancel' && <Loader2 size={13} className="animate-spin" aria-hidden />}
                      {t('billing.plan.cancelYes')}
                    </Button>
                    <Button size="sm" variant="secondary" onClick={() => setConfirmCancel(false)} disabled={busy !== null}>
                      {t('billing.plan.keep')}
                    </Button>
                  </>
                ) : (
                  <Button size="sm" variant="ghost" onClick={() => setConfirmCancel(true)} disabled={busy !== null}>
                    {t('billing.plan.cancel')}
                  </Button>
                )}
              </div>
            </>
          ) : (
            <p className="mt-1 text-[13px] text-text-mid">{t('billing.plan.noPlan')}</p>
          )}
          {picked.pending && (!current || picked.pending.plan !== current.plan) && (
            <p className="mt-2 text-[12.5px] text-text-mid">
              {t('billing.plan.pending', { plan: picked.pending.plan_label })}{' '}
              <a className="font-semibold text-[var(--brand-ink)] underline" href={picked.pending.checkout_url}>
                {t('billing.plan.continuePay')}
              </a>
            </p>
          )}
        </div>
      )}

      {data && data.ready && picked && data.plans.length > 0 && (
        <>
          <div className="mt-4 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
            {data.plans.map((p) => {
              const mine = current?.plan === p.slug
              const highlight = !current && chosen === p.slug
              return (
                <div
                  key={p.slug}
                  className={`flex flex-col rounded-xl border px-4 py-3 ${
                    highlight ? 'border-brand-400 bg-brand-400/5' : mine ? 'border-line-strong bg-fill-subtle' : 'border-line'
                  }`}
                >
                  <div className="text-[14px] font-semibold text-text-heading">{p.label}</div>
                  <div className="mt-0.5 text-[18px] font-semibold tabular-nums text-text-heading">
                    {money(p.price, p.currency)}
                    <span className="text-[12px] font-normal text-text-muted"> {t('billing.plan.month')}</span>
                  </div>
                  {p.limits_summary && <p className="mt-1 flex-1 text-[12px] text-text-muted">{p.limits_summary}</p>}
                  <div className="mt-3">
                    {mine ? (
                      <span className="inline-flex items-center gap-1 text-[12.5px] font-semibold text-[var(--green-ink)]">
                        <CheckCircle2 size={14} aria-hidden /> {t('billing.plan.yourPlan')}
                      </span>
                    ) : (
                      <Button
                        size="sm"
                        variant={highlight ? 'primary' : current ? 'secondary' : 'primary'}
                        onClick={() => buy(p.slug)}
                        disabled={busy !== null}
                      >
                        {busy === p.slug ? (
                          <Loader2 size={13} className="animate-spin" aria-hidden />
                        ) : (
                          <CreditCard size={13} aria-hidden />
                        )}
                        {busy === p.slug
                          ? t('billing.plan.opening')
                          : current
                            ? t('billing.plan.switchTo', { plan: p.label })
                            : t('billing.plan.choose', { plan: p.label })}
                      </Button>
                    )}
                  </div>
                </div>
              )
            })}
          </div>
          {current && <p className="mt-2 text-[11.5px] text-text-muted">{t('billing.plan.changeNote')}</p>}
        </>
      )}

      {error && (
        <p role="alert" className="mt-3 text-[12.5px] text-[var(--red-ink)]">
          {error}
        </p>
      )}

      {picked && (
        <>
          <div className="eyebrow mt-5">{t('billing.plan.receipts')}</div>
          {picked.invoices.length === 0 ? (
            <p className="mt-1 text-[12.5px] text-text-muted">{t('billing.plan.noReceipts')}</p>
          ) : (
            <ul className="mt-1 flex flex-col gap-1">
              {picked.invoices.map((i) => {
                const unpaid = i.status === 'failed' || i.status === 'open'
                return (
                  <li key={i.id} className="flex flex-wrap items-baseline gap-x-2 text-[12.5px] text-text-mid">
                    {(i.paid_at ?? i.period_start) && (
                      <span className="tabular-nums text-text-muted">{f.date((i.paid_at ?? i.period_start)!)}</span>
                    )}
                    <span className="font-semibold tabular-nums text-text-high">{money(i.amount, i.currency)}</span>
                    {i.number && <span className="text-text-muted">{i.number}</span>}
                    <span className={unpaid ? 'text-[var(--red-ink)]' : 'text-text-muted'}>
                      · {INVOICE_STATUS[i.status] ? t(INVOICE_STATUS[i.status]) : i.status}
                    </span>
                    {i.hosted_url && (
                      <a
                        className="inline-flex items-center gap-1 font-semibold text-[var(--brand-ink)] underline"
                        href={i.hosted_url}
                        target="_blank"
                        rel="noopener noreferrer"
                      >
                        {unpaid ? t('billing.plan.payNow') : t('billing.plan.receipt')}
                        <ExternalLink size={11} aria-hidden />
                      </a>
                    )}
                  </li>
                )
              })}
            </ul>
          )}
        </>
      )}
    </Card>
  )
}
