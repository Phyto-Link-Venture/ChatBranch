'use client'

/**
 * Settings → App & provider keys → "White-label connect": what a customer sees while connecting
 * Instagram, Messenger or TikTok through the managed connection. Three optional parts:
 *   - headless (no Zernio screen at all; a Facebook Page is picked on /channels — ManagedPagePicker)
 *   - the brand of Zernio's welcome screen (used when headless is off)
 *   - the deployment's own connect subdomain (CNAME + TXT records, then Check)
 *   - its own Meta / TikTok app, so the platform's permission screen shows its name
 *
 * GET/PUT /api/social/white-label, POST/DELETE …/domain, POST …/domain/verify,
 * POST/DELETE …/apps[/{platform}] — all `app_keys.manage`. The client secret is sent once
 * and never comes back.
 */

import { useCallback, useEffect, useState } from 'react'
import { AlertCircle, CheckCircle, Copy, Globe, Loader2, RefreshCw, ShieldCheck, Trash2 } from 'lucide-react'
import { Button } from '@/components/ui/Button'
import { Toggle } from '@/components/ui/Toggle'
import { Advanced } from '@/components/ui/Advanced'
import { useAccess } from '@/lib/useAccess'
import { errMessage, isNotSetUp, zernioApi } from '@/lib/zernio'
import { useT } from '@/i18n'

const inputCls =
  'w-full rounded-lg border border-line-strong bg-card px-3 py-2 text-[12.5px] text-text-primary outline-none transition-colors focus:border-brand-400'

interface DnsRecord {
  type: string
  name: string
  host: string
  value: string
}

interface WlApp {
  platform: string
  label: string
  configured: boolean
  client_id?: string | null
  redirect_uri: string
}

interface WhiteLabel {
  configured: boolean
  headless: boolean
  brand_name: string
  logo_url: string
  primary_color: string
  domain: null | {
    hostname: string
    status: string
    ownership_verified: boolean
    connect_enabled: boolean
    live: boolean
    records: DnsRecord[]
  }
  apps: WlApp[]
  hides_connection_service: boolean
  warning?: string | null
}

function CopyButton({ text }: { text: string }) {
  const t = useT()
  const [done, setDone] = useState(false)
  return (
    <button
      type="button"
      className="inline-flex shrink-0 items-center gap-1 rounded-md px-1.5 py-0.5 text-[10.5px] font-semibold text-brand-300 hover:bg-fill"
      onClick={() => {
        void navigator.clipboard?.writeText(text).then(() => {
          setDone(true)
          window.setTimeout(() => setDone(false), 1500)
        })
      }}
    >
      <Copy size={11} aria-hidden /> {done ? t('managed.whiteLabel.copied') : t('managed.whiteLabel.copy')}
    </button>
  )
}

export function ZernioWhiteLabelCard() {
  const t = useT()
  const { ready, can } = useAccess()
  const canKeys = can('app_keys.manage')
  const [wl, setWl] = useState<WhiteLabel | null>(null)
  const [state, setState] = useState<'loading' | 'ok' | 'hidden'>('loading')
  const [busy, setBusy] = useState('')
  const [msg, setMsg] = useState<{ ok: boolean; text: string } | null>(null)
  const [brand, setBrand] = useState({ brand_name: '', logo_url: '', primary_color: '' })
  const [host, setHost] = useState('')
  const [app, setApp] = useState<Record<string, { client_id: string; client_secret: string }>>({})

  const apply = useCallback((w: WhiteLabel) => {
    setWl(w)
    setBrand({ brand_name: w.brand_name, logo_url: w.logo_url, primary_color: w.primary_color })
    if (w.warning) setMsg({ ok: false, text: w.warning })
  }, [])

  const load = useCallback(async () => {
    try {
      apply(await zernioApi<WhiteLabel>('social/white-label'))
      setState('ok')
    } catch {
      // no access, or a server without white-label: nothing to show
      setState('hidden')
    }
  }, [apply])

  useEffect(() => {
    if (ready && canKeys) void load()
    else if (ready) setState('hidden')
  }, [ready, canKeys, load])

  const run = async (name: string, path: string, init: RequestInit, okText?: string) => {
    setBusy(name)
    setMsg(null)
    try {
      const w = await zernioApi<WhiteLabel>(path, init)
      apply(w)
      if (okText && !w.warning) setMsg({ ok: true, text: okText })
      return true
    } catch (e) {
      setMsg({ ok: false, text: isNotSetUp(e) ? t('managed.zernio.notSetUpBody') : errMessage(e) })
      return false
    } finally {
      setBusy('')
    }
  }

  if (!ready || state === 'hidden') return null
  if (state === 'loading' || !wl) {
    return (
      <div className="flex items-center gap-1.5 text-[12px] text-text-muted">
        <Loader2 size={13} className="animate-spin" aria-hidden /> {t('common.status.loading')}
      </div>
    )
  }

  const d = wl.domain
  const domainStatus = !d
    ? null
    : d.live
      ? t('managed.whiteLabel.status.live')
      : d.status === 'failed'
        ? t('managed.whiteLabel.status.failed')
        : d.ownership_verified
          ? t('managed.whiteLabel.status.verified')
          : t('managed.whiteLabel.status.pending')

  return (
    <section data-tour="appkeys-whitelabel" aria-labelledby="wl-h" className="flex flex-col gap-3">
      <div>
        <div className="flex items-center gap-2">
          <ShieldCheck size={15} className="text-brand-300" aria-hidden />
          <h2 id="wl-h" className="text-[14px] font-extrabold tracking-[-0.3px] text-text-heading">
            {t('managed.whiteLabel.title')}
          </h2>
        </div>
        <p className="mt-0.5 max-w-[720px] text-[11px] leading-relaxed text-text-muted">{t('managed.whiteLabel.hint')}</p>
      </div>

      <div className="flex max-w-[860px] flex-col gap-4 rounded-xl border border-line bg-card p-4">
        {msg && (
          <div
            role={msg.ok ? 'status' : 'alert'}
            className={`flex items-start gap-2 rounded-lg border px-3 py-2 text-[12px] ${
              msg.ok ? 'border-green/25 bg-green/10' : 'border-red/25 bg-red/10'
            }`}
            style={{ color: msg.ok ? 'var(--green-ink)' : 'var(--red-ink)' }}
          >
            {msg.ok ? <CheckCircle size={13} className="mt-0.5 shrink-0" aria-hidden /> : <AlertCircle size={13} className="mt-0.5 shrink-0" aria-hidden />}
            {msg.text}
          </div>
        )}

        <p
          className="text-[12px] font-semibold"
          style={{ color: wl.hides_connection_service ? 'var(--green-ink)' : 'var(--amber-ink)' }}
        >
          {wl.hides_connection_service ? t('managed.whiteLabel.summaryOn') : t('managed.whiteLabel.summaryOff')}
        </p>

        {/* Headless */}
        <div className="flex items-start justify-between gap-3">
          <div>
            <div className="text-[12.5px] font-bold text-text-high">{t('managed.whiteLabel.headless')}</div>
            <div className="text-[11px] leading-relaxed text-text-muted">{t('managed.whiteLabel.headlessHint')}</div>
          </div>
          <Toggle
            on={wl.headless}
            label={t('managed.whiteLabel.headless')}
            onChange={(v) =>
              void run('headless', 'social/white-label', { method: 'PUT', body: JSON.stringify({ headless: v }) })
            }
          />
        </div>

        {/* Connect domain */}
        <div className="flex flex-col gap-2 border-t border-line pt-3">
          <span className="flex items-center gap-1.5 text-[12.5px] font-bold text-text-high">
            <Globe size={12} aria-hidden /> {t('managed.whiteLabel.domain')}
            {domainStatus && (
              <span
                className={`rounded-full px-2 py-px text-[10px] font-bold ${
                  d?.live ? 'bg-green/15 text-green-300' : 'bg-amber/15 text-amber-300'
                }`}
              >
                {domainStatus}
              </span>
            )}
          </span>
          <span className="text-[11px] leading-relaxed text-text-muted">{t('managed.whiteLabel.domainHint')}</span>
          {!d ? (
            <div className="flex flex-wrap items-center gap-2">
              <input
                value={host}
                onChange={(e) => setHost(e.target.value)}
                placeholder={t('managed.whiteLabel.hostnamePlaceholder')}
                aria-label={t('managed.whiteLabel.hostname')}
                className={`${inputCls} max-w-[340px] flex-1`}
              />
              <Button
                size="sm"
                disabled={!host.trim() || busy !== '' || !wl.configured}
                onClick={() =>
                  void run('domain', 'social/white-label/domain', {
                    method: 'POST',
                    body: JSON.stringify({ hostname: host.trim() }),
                  }).then((ok) => ok && setHost(''))
                }
              >
                {busy === 'domain' && <Loader2 size={12} className="animate-spin" aria-hidden />}
                {t('managed.whiteLabel.addDomain')}
              </Button>
            </div>
          ) : (
            <>
              <span className="font-mono text-[12px] text-text-high">{d.hostname}</span>
              {!d.live && d.records.length > 0 && (
                <div className="flex flex-col gap-1">
                  <span className="text-[11px] font-semibold text-text-mid">{t('managed.whiteLabel.recordsTitle')}</span>
                  <div className="overflow-x-auto rounded-lg border border-line">
                    <table className="w-full text-left text-[11.5px]">
                      <thead className="bg-fill-subtle text-text-muted">
                        <tr>
                          <th className="px-2 py-1 font-semibold">{t('managed.whiteLabel.recordType')}</th>
                          <th className="px-2 py-1 font-semibold">{t('managed.whiteLabel.recordHost')}</th>
                          <th className="px-2 py-1 font-semibold">{t('managed.whiteLabel.recordValue')}</th>
                        </tr>
                      </thead>
                      <tbody>
                        {d.records.map((r) => (
                          <tr key={`${r.type}-${r.name}`} className="border-t border-line">
                            <td className="px-2 py-1 font-bold text-text-high">{r.type}</td>
                            <td className="px-2 py-1 font-mono text-text-mid">
                              <span className="inline-flex items-center gap-1">
                                {r.host || r.name} <CopyButton text={r.host || r.name} />
                              </span>
                            </td>
                            <td className="break-all px-2 py-1 font-mono text-text-mid">
                              <span className="inline-flex items-center gap-1">
                                {r.value} <CopyButton text={r.value} />
                              </span>
                            </td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                  </div>
                </div>
              )}
              <div className="flex flex-wrap gap-2">
                {!d.live && (
                  <Button
                    size="sm"
                    variant="secondary"
                    disabled={busy !== ''}
                    onClick={() => void run('verify', 'social/white-label/domain/verify', { method: 'POST' })}
                  >
                    {busy === 'verify' ? <Loader2 size={12} className="animate-spin" aria-hidden /> : <RefreshCw size={12} aria-hidden />}
                    {t('managed.whiteLabel.check')}
                  </Button>
                )}
                <Button
                  size="sm"
                  variant="ghost"
                  disabled={busy !== ''}
                  onClick={() => {
                    if (!window.confirm(t('managed.whiteLabel.removeDomainConfirm', { host: d.hostname }))) return
                    void run('remove-domain', 'social/white-label/domain', { method: 'DELETE' })
                  }}
                >
                  <Trash2 size={12} aria-hidden /> {t('managed.whiteLabel.remove')}
                </Button>
              </div>
            </>
          )}
        </div>

        <Advanced count={(wl.brand_name ? 1 : 0) + wl.apps.filter((a) => a.configured).length}>
          {/* Brand of the welcome screen (headless off) */}
          <div className="flex flex-col gap-2">
            <div>
              <div className="text-[12.5px] font-bold text-text-high">{t('managed.whiteLabel.brand')}</div>
              <div className="text-[11px] leading-relaxed text-text-muted">{t('managed.whiteLabel.brandHint')}</div>
            </div>
            <div className="grid gap-2 sm:grid-cols-3">
              <input
                value={brand.brand_name}
                onChange={(e) => setBrand({ ...brand, brand_name: e.target.value })}
                placeholder={t('managed.whiteLabel.brandName')}
                aria-label={t('managed.whiteLabel.brandName')}
                className={inputCls}
              />
              <input
                value={brand.logo_url}
                onChange={(e) => setBrand({ ...brand, logo_url: e.target.value })}
                placeholder={t('managed.whiteLabel.logoUrl')}
                aria-label={t('managed.whiteLabel.logoUrl')}
                className={inputCls}
              />
              <input
                value={brand.primary_color}
                onChange={(e) => setBrand({ ...brand, primary_color: e.target.value })}
                placeholder={t('managed.whiteLabel.color')}
                aria-label={t('managed.whiteLabel.color')}
                className={inputCls}
              />
            </div>
            <div>
              <Button
                size="sm"
                variant="secondary"
                disabled={busy !== ''}
                onClick={() =>
                  void run(
                    'brand',
                    'social/white-label',
                    { method: 'PUT', body: JSON.stringify(brand) },
                    t('managed.whiteLabel.saved'),
                  )
                }
              >
                {busy === 'brand' && <Loader2 size={12} className="animate-spin" aria-hidden />}
                {t('managed.whiteLabel.saveBrand')}
              </Button>
            </div>
          </div>

          {/* Own platform apps */}
          <div className="mt-4 flex flex-col gap-2 border-t border-line pt-3">
            <div>
              <div className="text-[12.5px] font-bold text-text-high">{t('managed.whiteLabel.apps')}</div>
              <div className="text-[11px] leading-relaxed text-text-muted">{t('managed.whiteLabel.appsHint')}</div>
            </div>
            {wl.apps.map((a) => {
              const draft = app[a.platform] ?? { client_id: '', client_secret: '' }
              return (
                <div key={a.platform} className="flex flex-col gap-1.5 rounded-lg border border-line p-3">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <span className="text-[12px] font-bold text-text-high">{a.label}</span>
                    <span className={`text-[11px] font-semibold ${a.configured ? 'text-green-300' : 'text-text-muted'}`}>
                      {a.configured
                        ? t('managed.whiteLabel.usingApp', { client: a.client_id ?? '' })
                        : t('managed.whiteLabel.zernioApp')}
                    </span>
                  </div>
                  <div className="flex flex-wrap items-center gap-1 text-[11px] text-text-muted">
                    {t('managed.whiteLabel.redirectUri')}:
                    <span className="break-all font-mono text-text-mid">{a.redirect_uri}</span>
                    <CopyButton text={a.redirect_uri} />
                  </div>
                  {a.configured ? (
                    <div>
                      <Button
                        size="sm"
                        variant="ghost"
                        disabled={busy !== ''}
                        onClick={() => {
                          if (!window.confirm(t('managed.whiteLabel.removeAppConfirm', { platform: a.label }))) return
                          void run(`rm-${a.platform}`, `social/white-label/apps/${a.platform}`, { method: 'DELETE' })
                        }}
                      >
                        <Trash2 size={12} aria-hidden /> {t('managed.whiteLabel.remove')}
                      </Button>
                    </div>
                  ) : (
                    <div className="flex flex-wrap items-center gap-2">
                      <input
                        value={draft.client_id}
                        onChange={(e) => setApp({ ...app, [a.platform]: { ...draft, client_id: e.target.value } })}
                        placeholder={t('managed.whiteLabel.clientId')}
                        aria-label={t('managed.whiteLabel.clientId')}
                        className={`${inputCls} max-w-[240px] flex-1`}
                      />
                      <input
                        type="password"
                        autoComplete="off"
                        value={draft.client_secret}
                        onChange={(e) => setApp({ ...app, [a.platform]: { ...draft, client_secret: e.target.value } })}
                        placeholder={t('managed.whiteLabel.clientSecret')}
                        aria-label={t('managed.whiteLabel.clientSecret')}
                        className={`${inputCls} max-w-[240px] flex-1`}
                      />
                      <Button
                        size="sm"
                        disabled={!draft.client_id.trim() || !draft.client_secret.trim() || busy !== '' || !wl.configured}
                        onClick={() =>
                          void run(`app-${a.platform}`, 'social/white-label/apps', {
                            method: 'POST',
                            body: JSON.stringify({ platform: a.platform, ...draft }),
                          }).then((ok) => ok && setApp({ ...app, [a.platform]: { client_id: '', client_secret: '' } }))
                        }
                      >
                        {busy === `app-${a.platform}` && <Loader2 size={12} className="animate-spin" aria-hidden />}
                        {t('managed.whiteLabel.addApp')}
                      </Button>
                    </div>
                  )}
                </div>
              )
            })}
          </div>
        </Advanced>
      </div>
    </section>
  )
}
