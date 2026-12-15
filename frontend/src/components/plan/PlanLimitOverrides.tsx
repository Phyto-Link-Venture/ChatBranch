'use client'

import { useCallback, useEffect, useState } from 'react'
import { Loader2, Pencil } from 'lucide-react'
import { Button } from '@/components/ui/Button'
import { Card, CardTitle } from '@/components/ui/Card'
import { Modal } from '@/components/ui/Modal'
import { aiApi } from '@/lib/aiMonitor'
import { planLimits, type PlanLimits, type PlanUsage } from '@/lib/planLimits'
import { useFormat, useT } from '@/i18n'
import { PlanLimitsFields, limitsSummary } from './PlanLimitsFields'

interface OverrideRow {
  entity_id: number
  entity: string
  slug: string | null
  no_limits: boolean
  limits: PlanLimits
}

interface Payload {
  companies: { slug: string; usage: PlanUsage }[]
  overrides: OverrideRow[]
}

/**
 * Settings → AI billing: every company with the limits its plan gives it and
 * what it uses now, plus custom limits for one company (or none at all, to keep
 * an existing client working as before). billing.manage.
 */
export function PlanLimitOverrides() {
  const t = useT()
  const f = useFormat()
  const [data, setData] = useState<Payload | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [editing, setEditing] = useState<{ slug: string; name: string; limits: PlanLimits | null; had: boolean } | null>(null)
  const [busy, setBusy] = useState(false)
  const [modalError, setModalError] = useState<string | null>(null)

  const load = useCallback(() => {
    aiApi<Payload>('billing/plan-limits')
      .then((d) => {
        setData(d)
        setError(null)
      })
      .catch((e: Error) => setError(e.message))
  }, [])
  useEffect(load, [load])

  const save = async (clear: boolean) => {
    if (!editing) return
    setBusy(true)
    setModalError(null)
    try {
      await planLimits.setOverride(editing.slug, editing.limits, clear)
      setEditing(null)
      load()
    } catch (e) {
      setModalError((e as Error).message)
    } finally {
      setBusy(false)
    }
  }

  if (error) return <Card><p className="text-[12.5px] text-[var(--red-ink)]">{error}</p></Card>
  if (!data)
    return (
      <Card>
        <Loader2 size={14} className="animate-spin" aria-hidden /> {t('common.status.loading')}
      </Card>
    )

  const overrideFor = (slug: string) => data.overrides.find((o) => o.slug === slug)
  const num = (n: number) => f.number(n)

  return (
    <Card data-tour="plan-limits">
      <CardTitle>{t('billing.limits.overridesTitle')}</CardTitle>
      <p className="mt-1 text-[12.5px] text-text-muted">{t('billing.limits.overridesHelp')}</p>
      <div className="mt-3 overflow-x-auto">
        <table className="w-full text-left text-[12.5px]">
          <thead className="text-[11.5px] uppercase tracking-wide text-text-muted">
            <tr>
              <th className="py-2 pr-3 font-semibold">{t('billing.plans.colCompany')}</th>
              <th className="py-2 pr-3 font-semibold">{t('billing.limits.colLimits')}</th>
              <th className="py-2 pr-3 font-semibold">{t('billing.limits.colUsed')}</th>
              <th className="py-2" />
            </tr>
          </thead>
          <tbody>
            {data.companies.map(({ slug, usage }) => {
              const point = usage.plans[0]
              const own = overrideFor(slug)
              return (
                <tr key={slug} className="border-t border-line align-top">
                  <td className="py-2 pr-3 font-semibold text-text-high">{usage.entity}</td>
                  <td className="py-2 pr-3 text-text-mid">
                    {own && (
                      <span className="mr-1.5 rounded bg-fill-subtle px-1.5 py-0.5 text-[11px] font-semibold">
                        {t('billing.limits.overrideBadge')}
                      </span>
                    )}
                    {point ? (
                      <>
                        {point.source !== 'override' && <span className="font-semibold">{point.plan_label} · </span>}
                        {limitsSummary(point.limits, t, num)}
                      </>
                    ) : (
                      t('billing.limits.noPlanLimits')
                    )}
                  </td>
                  <td className="py-2 pr-3 text-text-mid">
                    {point
                      ? [
                          point.limits.channels != null
                            ? `${t('billing.limits.channels')} ${t('billing.limits.usedOf', { used: num(point.used.channels), max: num(point.limits.channels) })}`
                            : null,
                          point.limits.staff != null
                            ? `${t('billing.limits.staff')} ${t('billing.limits.usedOf', { used: num(point.used.staff), max: num(point.limits.staff) })}`
                            : null,
                          point.limits.ai_replies != null
                            ? `${t('billing.limits.aiReplies')} ${t('billing.limits.usedOf', { used: num(point.used.ai_replies), max: num(point.limits.ai_replies) })}`
                            : null,
                        ]
                          .filter(Boolean)
                          .join(' · ')
                      : '—'}
                  </td>
                  <td className="py-2 text-right">
                    <Button
                      size="sm"
                      variant="ghost"
                      onClick={() => {
                        setModalError(null)
                        setEditing({
                          slug,
                          name: usage.entity ?? slug,
                          limits: own ? (own.no_limits ? null : own.limits) : (point?.limits ?? null),
                          had: !!own,
                        })
                      }}
                      aria-label={`${t('billing.limits.editLimits')} — ${usage.entity}`}
                    >
                      <Pencil size={13} aria-hidden /> {t('billing.limits.editLimits')}
                    </Button>
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>

      {editing && (
        <Modal
          open
          onClose={() => setEditing(null)}
          title={t('billing.limits.overrideModalTitle', { name: editing.name })}
          footer={
            <div className="flex flex-wrap justify-end gap-2">
              {editing.had && (
                <Button variant="secondary" onClick={() => save(true)} disabled={busy}>
                  {t('billing.limits.overrideFollowPlan')}
                </Button>
              )}
              <Button variant="primary" onClick={() => save(false)} disabled={busy}>
                {t('billing.limits.overrideSave')}
              </Button>
            </div>
          }
        >
          {modalError && (
            <div role="alert" className="mb-3 rounded-lg bg-red-400/10 px-3 py-2 text-[12.5px] text-[var(--red-ink)]">
              {modalError}
            </div>
          )}
          <PlanLimitsFields
            value={editing.limits}
            onChange={(limits) => setEditing({ ...editing, limits })}
            usageChoiceLabel={t('billing.limits.overrideNoLimits')}
          />
        </Modal>
      )}
    </Card>
  )
}
