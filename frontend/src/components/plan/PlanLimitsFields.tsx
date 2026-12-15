'use client'

import { Advanced } from '@/components/ui/Advanced'
import { Button } from '@/components/ui/Button'
import { channelLabelFor } from '@/components/ui/ChannelLogo'
import { useT, type TFunction } from '@/i18n'
import { PLAN_CHANNEL_KINDS, PLAN_FEATURES, PLAN_PRESETS, type PlanFeature, type PlanLimits } from '@/lib/planLimits'

const fieldCls =
  'w-full rounded-lg border border-line-strong bg-card px-3 py-2 text-[13px] text-text-primary outline-none transition-colors placeholder:text-text-faint focus:border-brand-400'

const FEATURE_KEYS = {
  bookings: 'billing.limits.featureBookings',
  journeys: 'billing.limits.featureJourneys',
  voice_calls: 'billing.limits.featureVoiceCalls',
  api: 'billing.limits.featureApi',
} as const

/** "" ⇄ null: an empty box is "no limit". */
const toNum = (v: string): number | null => (v.trim() === '' ? null : Math.max(0, Math.floor(Number(v))))

export function featureLabel(f: PlanFeature, t: TFunction): string {
  return t(FEATURE_KEYS[f])
}

/** Are these limits empty (= billed by usage, nothing capped)? */
export function noLimits(l: PlanLimits | null | undefined): boolean {
  if (!l) return true
  const nums = [l.channels, l.other_channels, l.staff, l.branches, l.ai_replies]
  const perChannel = l.per_channel ? Object.keys(l.per_channel).length : 0
  return nums.every((n) => n == null) && perChannel === 0 && PLAN_FEATURES.every((f) => l[f] !== false)
}

/** "1 channel · 2 staff logins · 280 AI replies a month · without API and MCP" in the reader's language. */
export function limitsSummary(l: PlanLimits | null | undefined, t: TFunction, num: (n: number) => string): string {
  if (!l || noLimits(l)) return t('billing.limits.sumUsage')
  const parts: string[] = []
  if (l.channels != null) parts.push(t('billing.limits.sumChannels', { count: l.channels }))
  if (l.staff != null) parts.push(t('billing.limits.sumStaff', { count: l.staff }))
  if (l.branches != null)
    parts.push(l.branches === 0 ? t('billing.limits.sumNoBranches') : t('billing.limits.sumBranches', { count: l.branches }))
  if (l.ai_replies != null) parts.push(t('billing.limits.sumReplies', { count: num(l.ai_replies) }))
  const off = PLAN_FEATURES.filter((f) => l[f] === false).map((f) => featureLabel(f, t))
  if (off.length > 0) parts.push(t('billing.limits.sumWithout', { list: off.join(', ') }))
  return parts.join(' · ')
}

/**
 * The limits a plan (or one company's override) carries: a choice between
 * "billed by usage, no limits" and "set limits", the four numbers people
 * actually set, the features, and the per-channel limits under Advanced.
 */
export function PlanLimitsFields({
  value,
  onChange,
  usageChoiceLabel,
}: {
  value: PlanLimits | null
  onChange: (next: PlanLimits | null) => void
  /** The words for the "no limits" choice (a plan: billed by usage; an override: no limits for this company). */
  usageChoiceLabel?: string
}) {
  const t = useT()
  const limited = value != null
  const l = value ?? {}
  const set = (patch: Partial<PlanLimits>) => onChange({ ...l, ...patch })
  const perChannel = l.per_channel ?? {}
  const perChannelCount = Object.keys(perChannel).length + (l.other_channels != null ? 1 : 0)

  const numberField = (key: 'channels' | 'staff' | 'branches' | 'ai_replies', label: string, help?: string) => (
    <label className="block">
      <span className="mb-1 block text-[12px] font-semibold text-text-high">{label}</span>
      <input
        type="number"
        min={0}
        step={1}
        inputMode="numeric"
        placeholder={t('billing.limits.noLimit')}
        value={l[key] ?? ''}
        onChange={(e) => set({ [key]: toNum(e.target.value) })}
        className={fieldCls}
      />
      {help && <span className="mt-1 block text-[11.5px] text-text-muted">{help}</span>}
    </label>
  )

  return (
    <div className="space-y-3 rounded-xl border border-line p-3">
      <div>
        <p className="text-[12.5px] font-semibold text-text-heading">{t('billing.limits.title')}</p>
        <p className="mt-0.5 text-[11.5px] text-text-muted">{t('billing.limits.help')}</p>
      </div>
      <div className="flex flex-col gap-1.5 text-[12.5px] text-text-mid">
        <label className="flex items-center gap-2">
          <input type="radio" checked={!limited} onChange={() => onChange(null)} />
          {usageChoiceLabel ?? t('billing.limits.usageOnly')}
        </label>
        <label className="flex items-center gap-2">
          <input type="radio" checked={limited} onChange={() => onChange(value ?? { ...PLAN_PRESETS.starter })} />
          {t('billing.limits.withLimits')}
        </label>
      </div>

      {limited && (
        <>
          <div className="flex flex-wrap items-center gap-1.5">
            <span className="text-[11.5px] text-text-muted">{t('billing.limits.startFrom')}</span>
            {(['starter', 'growth', 'pro'] as const).map((p) => (
              <Button key={p} size="sm" variant="secondary" onClick={() => onChange({ ...PLAN_PRESETS[p] })}>
                {t(
                  p === 'starter'
                    ? 'billing.limits.presetStarter'
                    : p === 'growth'
                      ? 'billing.limits.presetGrowth'
                      : 'billing.limits.presetPro',
                )}
              </Button>
            ))}
          </div>
          <div className="grid gap-3 sm:grid-cols-2">
            {numberField('channels', t('billing.limits.channels'), t('billing.limits.channelsHelp'))}
            {numberField('staff', t('billing.limits.staff'))}
            {numberField('branches', t('billing.limits.branches'))}
            {numberField('ai_replies', t('billing.limits.aiReplies'), t('billing.limits.aiRepliesHelp'))}
          </div>
          <div>
            <p className="mb-1 text-[12px] font-semibold text-text-high">{t('billing.limits.included')}</p>
            <div className="flex flex-wrap gap-x-4 gap-y-1.5">
              {PLAN_FEATURES.map((f) => (
                <label key={f} className="flex items-center gap-2 text-[12.5px] text-text-mid">
                  <input type="checkbox" checked={l[f] !== false} onChange={(e) => set({ [f]: e.target.checked })} />
                  {featureLabel(f, t)}
                </label>
              ))}
            </div>
          </div>
          <Advanced label={t('billing.limits.perChannel')} hint={t('billing.limits.perChannelHelp')} count={perChannelCount}
            forceOpen={perChannelCount > 0}>
            <div className="grid gap-2 sm:grid-cols-3">
              {PLAN_CHANNEL_KINDS.map((kind) => (
                <label key={kind} className="block">
                  <span className="mb-1 block text-[11.5px] text-text-mid">{channelLabelFor(kind, t)}</span>
                  <input
                    type="number"
                    min={0}
                    step={1}
                    placeholder={t('billing.limits.noLimit')}
                    value={perChannel[kind] ?? ''}
                    onChange={(e) => {
                      const n = toNum(e.target.value)
                      const next = { ...perChannel }
                      if (n == null) delete next[kind]
                      else next[kind] = n
                      set({ per_channel: next })
                    }}
                    className={fieldCls}
                  />
                </label>
              ))}
              <label className="block">
                <span className="mb-1 block text-[11.5px] text-text-mid">{t('billing.limits.otherChannels')}</span>
                <input
                  type="number"
                  min={0}
                  step={1}
                  placeholder={t('billing.limits.noLimit')}
                  value={l.other_channels ?? ''}
                  onChange={(e) => set({ other_channels: toNum(e.target.value) })}
                  className={fieldCls}
                />
              </label>
            </div>
          </Advanced>
        </>
      )}
    </div>
  )
}
