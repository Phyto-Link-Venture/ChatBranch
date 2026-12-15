'use client'

import { useEffect, useState } from 'react'
import { Gauge } from 'lucide-react'
import { useEntity } from '@/lib/EntityContext'
import { useFormat, useT } from '@/i18n'
import { planLimits, PLAN_FEATURES, type PlanUsage, type PlanUsagePoint } from '@/lib/planLimits'
import { featureLabel } from './PlanLimitsFields'

type Show = 'channels' | 'staff' | 'branches' | 'ai_replies'

/**
 * "Your plan: Starter — 1 of 1 channels" for the company in view. Shows nothing
 * when the company has no plan limits (billed by usage) or the caller can't read
 * them, so pages for usage-billed clients look exactly as before.
 *
 * `show` picks the figures that matter on the page it sits on (Channels shows
 * channels, Users shows staff logins…); without it every figure is listed.
 */
export function PlanUsageCard({ show, className = '' }: { show?: Show[]; className?: string }) {
  const t = useT()
  const f = useFormat()
  const { activeEntity } = useEntity()
  const [usage, setUsage] = useState<PlanUsage | null>(null)
  const entity = activeEntity?.slug ?? null

  useEffect(() => {
    let alive = true
    planLimits
      .usage(entity)
      .then((u) => alive && setUsage(u))
      .catch(() => alive && setUsage(null))
    return () => {
      alive = false
    }
  }, [entity])

  if (!usage || !usage.limited || usage.plans.length === 0) return null
  const p: PlanUsagePoint = usage.plans[0]
  const name = p.source === 'override' ? t('billing.limits.customLimits') : (p.plan_label ?? p.plan ?? '')
  const keys: Show[] = show ?? ['channels', 'staff', 'branches', 'ai_replies']

  const line = (key: Show, label: string) => {
    const max = p.limits[key]
    const used = p.used[key]
    const full = max != null && used >= max
    return (
      <span key={key} className={full ? 'text-[var(--amber-ink)]' : 'text-text-mid'}>
        <span className="font-semibold text-text-high">{label}:</span>{' '}
        {max == null
          ? t('billing.limits.usedNoLimit', { used: f.number(used) })
          : t('billing.limits.usedOf', { used: f.number(used), max: f.number(max) })}
      </span>
    )
  }
  const labels: Record<Show, string> = {
    channels: t('billing.limits.channels'),
    staff: t('billing.limits.staff'),
    branches: t('billing.limits.branches'),
    ai_replies: t('billing.limits.aiReplies'),
  }
  const off = PLAN_FEATURES.filter((feat) => p.limits[feat] === false)

  return (
    <div
      className={`flex flex-wrap items-center gap-x-4 gap-y-1 rounded-xl border border-line bg-card px-3 py-2 text-[12.5px] ${className}`}
      data-tour="plan-usage"
    >
      <span className="flex items-center gap-1.5 font-semibold text-text-heading">
        <Gauge size={14} aria-hidden />
        {t('billing.limits.yourPlan', { plan: t('billing.limits.planFor', { plan: name, entity: p.at_entity }) })}
      </span>
      {keys.filter((k) => !(k === 'branches' && p.limits.branches == null)).map((k) => line(k, labels[k]))}
      {!show && off.length > 0 && (
        <span className="text-text-muted">
          {t('billing.limits.notIncluded')}: {off.map((feat) => featureLabel(feat, t)).join(', ')}
        </span>
      )}
    </div>
  )
}
