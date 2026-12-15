'use client'

/**
 * ChatBranch's own Facebook Page picker for a HEADLESS managed Messenger connect (white-label:
 * Settings → App & provider keys → White-label connect). After Facebook's sign-in the browser
 * comes back to /channels with
 *   ?step=select_page&profileId=…&tempToken=…&userProfile=…
 * — no Zernio screen in between. This lists that sign-in's Pages
 * (POST /api/social/connect/facebook/pages) and connects the chosen one
 * (POST /api/social/connect/facebook/select). The query is read once and wiped from the
 * address bar at once, so the short-lived token never lingers in history.
 */

import { useEffect, useState } from 'react'
import { AlertTriangle, Check, Loader2 } from 'lucide-react'
import { Modal } from '@/components/ui/Modal'
import { Button } from '@/components/ui/Button'
import { errMessage, zernioApi } from '@/lib/zernio'
import { useT } from '@/i18n'

interface Page {
  id: string
  name: string
  username?: string
  category?: string
  avatar?: string | null
}

interface Pending {
  profile_id: string
  temp_token: string
  user_profile: string
}

export function ManagedPagePicker({ onConnected }: { onConnected?: () => void }) {
  const t = useT()
  const [pending, setPending] = useState<Pending | null>(null)
  const [pages, setPages] = useState<Page[] | null>(null)
  const [pick, setPick] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [done, setDone] = useState('')

  useEffect(() => {
    try {
      const q = new URLSearchParams(window.location.search)
      if (q.get('step') !== 'select_page') return
      const p = {
        profile_id: q.get('profileId') ?? '',
        temp_token: q.get('tempToken') ?? '',
        user_profile: q.get('userProfile') ?? '',
      }
      // the token is short-lived and single-use: out of the address bar at once
      for (const k of ['step', 'profileId', 'tempToken', 'userProfile', 'platform', 'connect_token', 'zernio'])
        q.delete(k)
      const rest = q.toString()
      window.history.replaceState(null, '', `${window.location.pathname}${rest ? `?${rest}` : ''}`)
      if (p.profile_id && p.temp_token) setPending(p)
    } catch {
      /* nothing to pick */
    }
  }, [])

  useEffect(() => {
    if (!pending) return
    let live = true
    zernioApi<{ pages: Page[] }>('social/connect/facebook/pages', {
      method: 'POST',
      body: JSON.stringify({ profile_id: pending.profile_id, temp_token: pending.temp_token }),
    })
      .then((r) => {
        if (!live) return
        setPages(r.pages ?? [])
        if ((r.pages ?? []).length === 1) setPick(r.pages[0].id)
      })
      .catch((e) => live && setError(errMessage(e)))
    return () => {
      live = false
    }
  }, [pending])

  const connect = async () => {
    if (!pending || !pick) return
    setBusy(true)
    setError('')
    try {
      const r = await zernioApi<{ page_name?: string }>('social/connect/facebook/select', {
        method: 'POST',
        body: JSON.stringify({ ...pending, page_id: pick }),
      })
      const name = r.page_name || pages?.find((p) => p.id === pick)?.name || ''
      setPending(null)
      setDone(t('managed.pagePicker.connected', { name }))
      onConnected?.()
    } catch (e) {
      setError(errMessage(e))
    } finally {
      setBusy(false)
    }
  }

  if (done) {
    return (
      <div role="status" className="flex items-center gap-1.5 text-[12.5px] font-semibold" style={{ color: 'var(--green-ink)' }}>
        <Check size={13} aria-hidden /> {done}
      </div>
    )
  }
  if (!pending) return null

  return (
    <Modal
      open
      onClose={() => setPending(null)}
      title={t('managed.pagePicker.title')}
      subtitle={t('managed.pagePicker.subtitle')}
      size="sm"
      footer={
        <div className="flex justify-end gap-2">
          <Button variant="ghost" onClick={() => setPending(null)}>
            {t('common.actions.cancel')}
          </Button>
          <Button onClick={() => void connect()} disabled={!pick || busy}>
            {busy && <Loader2 size={12} className="animate-spin" aria-hidden />}
            {t('managed.pagePicker.connect')}
          </Button>
        </div>
      }
    >
      {error && (
        <div role="alert" className="mb-3 flex items-start gap-2 rounded-lg border border-red/25 bg-red/10 px-3 py-2 text-[12px]" style={{ color: 'var(--red-ink)' }}>
          <AlertTriangle size={13} className="mt-0.5 shrink-0" aria-hidden />
          {t('managed.pagePicker.failed', { detail: error })}
        </div>
      )}
      {pages === null && !error && (
        <div className="flex items-center gap-1.5 text-[12px] text-text-muted">
          <Loader2 size={13} className="animate-spin" aria-hidden /> {t('managed.pagePicker.loading')}
        </div>
      )}
      {pages !== null && pages.length === 0 && (
        <p className="text-[12.5px] text-text-mid">{t('managed.pagePicker.none')}</p>
      )}
      {pages !== null && pages.length > 0 && (
        <ul className="flex flex-col gap-1.5" role="radiogroup" aria-label={t('managed.pagePicker.title')}>
          {pages.map((p) => (
            <li key={p.id}>
              <button
                type="button"
                role="radio"
                aria-checked={pick === p.id}
                onClick={() => setPick(p.id)}
                className={`flex w-full items-center gap-2.5 rounded-lg border px-3 py-2 text-left transition-colors ${
                  pick === p.id ? 'border-brand-400 bg-brand-400/10' : 'border-line hover:bg-fill'
                }`}
              >
                {p.avatar ? (
                  // eslint-disable-next-line @next/next/no-img-element
                  <img src={p.avatar} alt="" className="h-7 w-7 shrink-0 rounded-full object-cover" />
                ) : (
                  <span className="h-7 w-7 shrink-0 rounded-full bg-fill" aria-hidden />
                )}
                <span className="min-w-0 flex-1">
                  <span className="block truncate text-[12.5px] font-bold text-text-high">{p.name}</span>
                  {(p.category || p.username) && (
                    <span className="block truncate text-[11px] text-text-muted">
                      {[p.category, p.username ? `@${p.username}` : ''].filter(Boolean).join(' · ')}
                    </span>
                  )}
                </span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </Modal>
  )
}
