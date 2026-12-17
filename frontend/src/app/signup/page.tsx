'use client'

import Link from 'next/link'
import { useEffect, useState, type FormEvent } from 'react'
import { AlertCircle, Loader2, MailCheck } from 'lucide-react'
import { API } from '@/lib/apiBase'
import { Logo } from '@/components/shell/Logo'
import { LanguageSwitcher } from '@/components/i18n/LanguageSwitcher'
import { useFormat, useI18n, useT, type MessageKey } from '@/i18n'

const INPUT =
  'h-11 w-full rounded-lg border border-line-strong bg-card px-3 text-[14px] text-text-primary outline-none transition-colors placeholder:text-text-faint focus:border-text-primary'

const ERRORS: Record<string, MessageKey> = {
  company_invalid: 'auth.signup.errors.company_invalid',
  username_invalid: 'auth.signup.errors.username_invalid',
  email_invalid: 'auth.signup.errors.email_invalid',
  username_taken: 'auth.signup.errors.username_taken',
  too_many_signups: 'auth.signup.errors.too_many_signups',
  rate_limited: 'auth.signup.errors.too_many_signups',
  send_failed: 'auth.signup.errors.send_failed',
}

type State = { kind: 'checking' } | { kind: 'closed' } | { kind: 'form' } | { kind: 'sent'; email: string }

/**
 * Self sign-up (public, rendered bare by the Shell like /login): a company name, a
 * username and an email → POST /api/auth/signup → "check your email". Nothing is
 * created until the emailed link is opened and a password chosen (/set-password?signup=…),
 * which makes a new company with this person as its admin. Shown only while the
 * organization has sign-up switched on (GET /api/auth/signup).
 */
export default function SignupPage() {
  const t = useT()
  const { locale } = useI18n()
  const [state, setState] = useState<State>({ kind: 'checking' })
  const [company, setCompany] = useState('')
  const [username, setUsername] = useState('')
  const [email, setEmail] = useState('')
  // a field people never see — bots fill every box
  const [website, setWebsite] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<{ text: string; field?: string } | null>(null)
  // the plan picked on the website (?plan=growth): carried through sign-up to its checkout
  const [plan, setPlan] = useState<{ slug: string; label: string; price: number; currency: string } | null>(null)
  const f = useFormat()

  useEffect(() => {
    let cancelled = false
    fetch(`${API}/auth/signup`)
      .then(async (res) => {
        if (cancelled) return
        const data = (await res.json().catch(() => ({}))) as {
          enabled?: boolean
          plans?: { slug: string; label: string; price: number; currency: string }[]
        }
        setState({ kind: res.ok && data.enabled ? 'form' : 'closed' })
        const wanted = (new URLSearchParams(window.location.search).get('plan') ?? '').trim().toLowerCase()
        const offer = wanted ? data.plans?.find((p) => p.slug === wanted) : undefined
        if (offer) setPlan(offer)
      })
      .catch(() => !cancelled && setState({ kind: 'closed' }))
    return () => {
      cancelled = true
    }
  }, [])

  const submit = async (e: FormEvent) => {
    e.preventDefault()
    setError(null)
    setBusy(true)
    try {
      const res = await fetch(`${API}/auth/signup`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          company: company.trim(),
          username: username.trim(),
          email: email.trim(),
          locale,
          website,
          plan: plan?.slug ?? '',
        }),
      })
      const data = (await res.json().catch(() => ({}))) as { code?: string; field?: string; detail?: string; email?: string }
      if (res.ok) {
        setState({ kind: 'sent', email: data.email || email.trim() })
        return
      }
      if (res.status === 404 && data.code === 'signup_disabled') return setState({ kind: 'closed' })
      const key = data.code ? ERRORS[data.code] : undefined
      setError({
        text: key ? t(key) : res.status >= 500 ? t('auth.signup.errors.unavailable') : data.detail || `HTTP ${res.status}`,
        field: data.field,
      })
    } catch {
      setError({ text: t('common.errors.network') })
    } finally {
      setBusy(false)
    }
  }

  const fieldClass = (name: string) => `${INPUT} ${error?.field === name ? 'border-red' : ''}`

  return (
    <div className="flex min-h-dvh flex-col items-center justify-center overflow-y-auto bg-app px-4 py-10">
      <div className="w-full max-w-[420px]">
        <div className="mb-8 flex justify-center">
          <Logo size={30} textClassName="text-[26px]" />
        </div>

        {state.kind === 'checking' && (
          <div role="status" className="flex items-center justify-center py-10 text-text-muted">
            <Loader2 size={16} className="animate-spin" aria-hidden />
          </div>
        )}

        {state.kind === 'closed' && (
          <div className="rounded-xl border border-line bg-card px-6 py-7 sm:px-8 sm:py-8">
            <h1 className="display text-[26px] leading-[1.1] text-text-heading">{t('auth.signup.closedTitle')}</h1>
            <p className="mt-2 text-[13.5px] leading-relaxed text-text-muted">{t('auth.signup.closedBody')}</p>
            <Link
              href="/login"
              className="mt-6 flex h-11 w-full items-center justify-center rounded-lg bg-primary text-[14px] font-semibold text-on-primary transition-opacity hover:opacity-90"
            >
              {t('auth.setPassword.toLogin')}
            </Link>
          </div>
        )}

        {state.kind === 'sent' && (
          <div className="rounded-xl border border-line bg-card px-6 py-7 sm:px-8 sm:py-8" role="status">
            <MailCheck size={22} className="text-[color:var(--green-ink)]" aria-hidden />
            <h1 className="display mt-3 text-[26px] leading-[1.1] text-text-heading">{t('auth.signup.sentTitle')}</h1>
            <p className="mt-2 text-[13.5px] leading-relaxed text-text-high">{t('auth.signup.sentBody', { email: state.email })}</p>
            <p className="mt-3 text-[12.5px] leading-relaxed text-text-muted">{t('auth.signup.sentHint')}</p>
            <Link href="/login" className="mt-6 block text-center text-[13px] font-semibold text-text-primary underline-offset-2 hover:underline">
              {t('auth.setPassword.toLogin')}
            </Link>
          </div>
        )}

        {state.kind === 'form' && (
          <form
            onSubmit={(e) => void submit(e)}
            className="rounded-xl border border-line bg-card px-6 py-7 sm:px-8 sm:py-8"
            aria-labelledby="signup-title"
          >
            <div className="eyebrow">{t('auth.signup.eyebrow')}</div>
            <h1 id="signup-title" className="display mt-1 text-[30px] leading-[1.05] text-text-heading">
              {t('auth.signup.title')}
            </h1>
            <p className="mt-1.5 text-[13.5px] text-text-muted">{t('auth.signup.subtitle')}</p>
            {plan && (
              <p className="mt-3 rounded-lg bg-fill-subtle px-3 py-2 text-[13px] text-text-high">
                {t('auth.signup.planPicked', { plan: plan.label, price: f.currency(plan.price, plan.currency) })}
              </p>
            )}
            <div className="mt-5 border-t border-text-primary/80" />

            <label className="mt-6 block">
              <span className="mb-1.5 block text-[12.5px] font-semibold text-text-high">{t('auth.signup.company')}</span>
              <input
                value={company}
                onChange={(e) => setCompany(e.target.value)}
                autoComplete="organization"
                maxLength={100}
                autoFocus
                className={fieldClass('company')}
              />
              <span className="mt-1 block text-[11.5px] text-text-muted">{t('auth.signup.companyHint')}</span>
            </label>

            <label className="mt-4 block">
              <span className="mb-1.5 block text-[12.5px] font-semibold text-text-high">{t('auth.signup.username')}</span>
              <input
                value={username}
                onChange={(e) => setUsername(e.target.value)}
                autoComplete="username"
                autoCapitalize="none"
                spellCheck={false}
                maxLength={30}
                className={fieldClass('username')}
              />
              <span className="mt-1 block text-[11.5px] text-text-muted">{t('auth.signup.usernameHint')}</span>
            </label>

            <label className="mt-4 block">
              <span className="mb-1.5 block text-[12.5px] font-semibold text-text-high">{t('auth.signup.email')}</span>
              <input
                type="email"
                value={email}
                onChange={(e) => setEmail(e.target.value)}
                autoComplete="email"
                maxLength={254}
                className={fieldClass('email')}
              />
              <span className="mt-1 block text-[11.5px] text-text-muted">{t('auth.signup.emailHint')}</span>
            </label>

            {/* never shown: a person leaves it empty, a bot fills it */}
            <input
              type="text"
              name="website"
              value={website}
              onChange={(e) => setWebsite(e.target.value)}
              tabIndex={-1}
              autoComplete="off"
              aria-hidden
              className="absolute left-[-10000px] h-px w-px overflow-hidden"
            />

            {error && (
              <div
                role="alert"
                className="mt-4 flex items-start gap-2 rounded-lg border border-red/30 bg-red/10 px-3 py-2 text-[12.5px] text-[color:var(--red-ink)]"
              >
                <AlertCircle size={14} className="mt-0.5 shrink-0" aria-hidden /> {error.text}
              </div>
            )}

            <button
              type="submit"
              disabled={busy || !company.trim() || !username.trim() || !email.trim()}
              className="mt-6 flex h-11 w-full cursor-pointer items-center justify-center gap-2 rounded-lg bg-primary text-[14px] font-semibold text-on-primary transition-opacity hover:opacity-90 disabled:cursor-not-allowed disabled:opacity-50"
            >
              {busy && <Loader2 size={15} className="animate-spin" aria-hidden />}
              {t('auth.signup.submit')}
            </button>

            <Link href="/login" className="mt-5 block text-center text-[12.5px] font-semibold text-text-primary underline-offset-2 hover:underline">
              {t('auth.signup.haveAccount')}
            </Link>
          </form>
        )}

        <LanguageSwitcher className="mt-6" />
      </div>
    </div>
  )
}
