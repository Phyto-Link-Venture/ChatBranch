'use client'

import Link from 'next/link'
import dynamic from 'next/dynamic'
import { usePathname, useRouter } from 'next/navigation'
import { useCallback, useEffect, useState, type ReactNode } from 'react'
import { Menu, MessageSquare, TrendingUp, Users } from 'lucide-react'
import { getAuth, logout, refreshIdentity, type AuthUser } from '@/lib/auth'
import { storedAppearance, syncAppearanceFromServer, type Appearance } from '@/lib/theme'
import { useEntityQuery } from '@/lib/EntityContext'
import { SideNav } from './SideNav'
import { TopBar } from './TopBar'
import { TopNav } from './TopNav'
import { HOME, canSee, firstVisibleHref, isActive, NAV_GROUPS, routeDef } from './nav'
import { RouteGuard } from './RouteGuard'
import { ErrorBoundary } from '@/components/ui/ErrorBoundary'
import { syncLocaleFromServer, useT, type MessageKey } from '@/i18n'
import { nextFrom, withNext } from '@/lib/nextPath'
import { syncGuidesFromServer } from '@/lib/tours'
import { syncTimeZoneFromServer } from '@/lib/timeZone'
import { resetNotifications } from './notificationsStore'
import { useLive } from './liveStore'
import { InstallHint } from './InstallHint'
import { TourProvider } from '@/components/tour/TourProvider'

/**
 * App chrome, Paper & Ink: a flush layout — the sidebar rail (surface, hairline
 * on its right), the top bar (hairline under it) and the content straight on
 * the paper. No floating panels, no gaps.
 *
 * The root applies the user's text-size setting: `zoom: var(--ui-zoom)` (set
 * by lib/theme.ts) with the height divided by the same factor, so the shell
 * still fills exactly one viewport at any size. The page column's margins and
 * width cap come from `.shell-content` (globals.css, --gutter / --content-max);
 * the sidebar's side and the desktop top-navigation layout are pure CSS on
 * <html data-nav-side / data-nav> so they apply before first paint.
 *
 * Below lg the rail becomes an off-canvas drawer and a bottom tab bar (Home ·
 * Chats · Contacts · More) takes over primary navigation, as on the phone
 * board. A few routes render full-bleed (they own the whole content height):
 * Chats, Journeys and Settings. Login, the Help Center, the offline page and
 * the welcome email's set-password page render bare.
 *
 * Auth guard: every non-public route requires a signed-in user.
 */

// The floating pieces render nothing until opened (or until mounted, for the
// dock), so they load as their own chunks after the page instead of riding in
// every page's first JavaScript. ssr: false — none of them draws on the server.
const PlanLimitDialog = dynamic(() => import('@/components/plan/PlanLimitDialog').then((m) => m.PlanLimitDialog), {
  ssr: false,
})
const CommandPalette = dynamic(() => import('./CommandPalette').then((m) => m.CommandPalette), { ssr: false })
const CampaignModal = dynamic(() => import('@/components/CampaignModal').then((m) => m.CampaignModal), { ssr: false })
const AssistantDock = dynamic(() => import('@/components/assistant/AssistantDock').then((m) => m.AssistantDock), {
  ssr: false,
})

const FULL_BLEED: string[] = ['/chats', '/journeys', '/flow-builder', '/settings']

/** Routes anyone may read, signed in or not, outside the operator shell
 *  (/set-password = the welcome email's one-time link to choose a password;
 *  /signup = self sign-up, which the API keeps closed unless the organization opens it). */
const PUBLIC_ROUTES = ['/help', '/offline', '/set-password', '/signup']

/** Token the appearance/identity sync last ran for — once per sign-in. */
let syncedToken: string | null = null
/** When whoami was last re-read on a navigation — so an organization turning on
 *  required two-step sign-in reaches open sessions within a minute. */
let identityCheckedAt = 0

/** Where a session that must change its initial password / set up two-step
 *  sign-in goes before anything else (rendered bare, like /login). */
const ACCOUNT_SETUP = '/account-setup'

/** Allowing an AI app to connect: one decision, rendered bare — no nav, nothing
 *  to wander off into while someone is being asked to grant access. */
const CONNECT = '/connect'

export function Shell({ children }: { children: ReactNode }) {
  const pathname = usePathname() || HOME
  const router = useRouter()
  const isLogin = pathname === '/login' || pathname === ACCOUNT_SETUP || pathname === CONNECT
  const isPublic = PUBLIC_ROUTES.some((p) => pathname === p || pathname.startsWith(p + '/'))
  const isFullBleed = FULL_BLEED.some((p) => pathname === p || pathname.startsWith(p + '/'))

  const [user, setUser] = useState<AuthUser | null>(null)
  // false until the session has been read on the client — pages wait for it
  const [authReady, setAuthReady] = useState(false)
  const [collapsed, setCollapsed] = useState(false)
  const [mobileNavOpen, setMobileNavOpen] = useState(false)
  const [searchOpen, setSearchOpen] = useState(false)
  const [assistantOpen, setAssistantOpen] = useState(false)

  useEffect(() => {
    // The rail's state: this browser's own toggle, else the appearance
    // preference "sidebar starts collapsed" (Settings → Appearance).
    let navStart = storedAppearance()?.navStart ?? 'expanded'
    try {
      const own = localStorage.getItem('nav-collapsed')
      setCollapsed(own === null ? navStart === 'collapsed' : own === '1')
    } catch {
      /* ignore */
    }
    // Changing that preference applies it now (and drops the browser's toggle).
    const onAppearance = (e: Event) => {
      const next = (e as CustomEvent<Appearance>).detail?.navStart
      if (!next || next === navStart) return
      navStart = next
      setCollapsed(next === 'collapsed')
      try {
        localStorage.removeItem('nav-collapsed')
      } catch {
        /* ignore */
      }
    }
    const onAuth = () => setUser(getAuth())
    // The browser chrome (installed app title bar, mobile address bar) takes
    // the paper colour of the theme the user actually chose, not the OS mode.
    const tintChrome = () => {
      const paper = getComputedStyle(document.documentElement).getPropertyValue('--app').trim()
      if (paper) document.querySelectorAll('meta[name="theme-color"]').forEach((m) => m.setAttribute('content', paper))
    }
    tintChrome()
    window.addEventListener('auth-change', onAuth)
    window.addEventListener('appearance-change', tintChrome)
    window.addEventListener('appearance-change', onAppearance)
    return () => {
      window.removeEventListener('auth-change', onAuth)
      window.removeEventListener('appearance-change', tintChrome)
      window.removeEventListener('appearance-change', onAppearance)
    }
  }, [])

  // Re-read the session on every navigation (login → home lands here with a
  // fresh token) and, once per sign-in, pull the user's saved look and their
  // current capabilities from the server.
  useEffect(() => {
    const u = getAuth()
    setUser(u)
    setAuthReady(true)
    if (u && u.token !== syncedToken) {
      syncedToken = u.token
      identityCheckedAt = Date.now()
      void syncAppearanceFromServer() // a 404 on an older API is harmless
      void syncLocaleFromServer() // the user's own language, else the organization default
      void syncTimeZoneFromServer() // which zone times are shown in (Settings → Time zone)
      void refreshIdentity()
      void syncGuidesFromServer(u.username) // closed page guides stay closed on every device
    } else if (u && Date.now() - identityCheckedAt > 60_000) {
      identityCheckedAt = Date.now()
      void refreshIdentity() // capabilities + a newly required account setup
    }
  }, [pathname])

  // A restricted session (initial password / required two-step sign-in) sees the
  // account-setup screen and nothing else — the API refuses everything else anyway.
  useEffect(() => {
    if (!authReady || !user) return
    // (a set-password link opened in a browser that holds someone's restricted session stays put)
    if (user.restriction && pathname !== ACCOUNT_SETUP && pathname !== '/set-password' && pathname !== '/signup') {
      // keep where they were going: the Allow page itself, or the `next` /login holds
      const { search } = window.location
      router.replace(withNext(ACCOUNT_SETUP, pathname === CONNECT ? pathname + search : nextFrom(search)))
    }
  }, [authReady, user, pathname, router])

  useEffect(() => {
    setMobileNavOpen(false)
    setSearchOpen(false)
  }, [pathname])

  useEffect(() => {
    // Signing in should come BACK here, not dump everyone on the dashboard — it is
    // what makes a deep link (and the Allow page an AI app opens) work for someone
    // who was not signed in yet.
    if (pathname !== CONNECT && !isLogin && !isPublic && !getAuth()) router.replace('/login')
    if (pathname === CONNECT && !getAuth()) {
      const here = pathname + (typeof window !== 'undefined' ? window.location.search : '')
      router.replace(`/login?next=${encodeURIComponent(here)}`)
    }
  }, [isLogin, isPublic, pathname, router])

  // Home (where sign-in lands) is the Dashboard; someone without it starts on
  // the first page they can open instead of a "no access" panel.
  useEffect(() => {
    if (!authReady || !user || pathname !== HOME) return
    const def = routeDef(HOME)
    if (def && !canSee(user, def)) {
      const next = firstVisibleHref(user)
      if (next !== HOME) router.replace(next)
    }
  }, [authReady, user, pathname, router])

  // Ctrl/⌘+K anywhere opens the command palette; Ctrl/⌘+J toggles Ask ChatBranch.
  useEffect(() => {
    if (isLogin || isPublic) return
    const onKey = (e: KeyboardEvent) => {
      if (!(e.ctrlKey || e.metaKey) || e.altKey) return
      const key = e.key.toLowerCase()
      if (key === 'k') {
        e.preventDefault()
        setSearchOpen((v) => !v)
      } else if (key === 'j') {
        e.preventDefault()
        setAssistantOpen((v) => !v)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [isLogin, isPublic])

  const toggleNav = () => {
    setCollapsed((c) => {
      const next = !c
      try {
        localStorage.setItem('nav-collapsed', next ? '1' : '0')
      } catch {
        /* ignore */
      }
      return next
    })
  }

  const signOut = useCallback(async () => {
    await logout()
    syncedToken = null
    resetNotifications()
    setUser(null)
    router.replace('/login')
  }, [router])

  // body never scrolls (the shell's panes do) — bare pages scroll the DOCUMENT
  // instead (html.page-scroll in globals.css): the only scrolling iOS Safari
  // handles reliably (momentum, the collapsing address bar, #anchor jumps)
  if (isLogin || isPublic) return <PageScroll>{children}</PageScroll>
  // on its way to the account-setup screen: never mount (or fetch for) the app
  if (user?.restriction) return null

  return (
    <TourProvider>
    <div
      className="shell-root flex overflow-hidden bg-app text-text-primary"
      style={{ zoom: 'var(--ui-zoom)', height: 'calc(100dvh / var(--ui-zoom))' } as React.CSSProperties}
    >
      {mobileNavOpen && (
        <div
          className="fixed inset-0 z-40 animate-fadeIn lg:hidden"
          style={{ background: 'var(--scrim)' }}
          onClick={() => setMobileNavOpen(false)}
          aria-hidden="true"
        />
      )}
      <div className="print-hide contents">
      <SideNav
        user={user}
        collapsed={collapsed}
        onToggle={toggleNav}
        mobileOpen={mobileNavOpen}
        onCloseMobile={() => setMobileNavOpen(false)}
        onSignOut={() => void signOut()}
      />
      </div>

      <div className="shell-column flex min-w-0 flex-1 flex-col">
        <div className="print-hide contents">
        {/* desktop "top navigation" layout only — hidden by CSS otherwise */}
        <TopNav user={user} onSignOut={() => void signOut()} />
        <TopBar
          user={user}
          onOpenMobileNav={() => setMobileNavOpen(true)}
          onOpenSearch={() => setSearchOpen(true)}
          assistantOpen={assistantOpen}
          onToggleAssistant={() => setAssistantOpen((v) => !v)}
        />
        </div>

        <main className="flex min-h-0 flex-1 flex-col overflow-hidden">
          {isFullBleed ? (
            <div className="min-h-0 flex-1">
              <RouteGuard user={user} ready={authReady} pathname={pathname}>
                {children}
              </RouteGuard>
            </div>
          ) : (
            <div className="shell-content flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto">
              <RouteGuard user={user} ready={authReady} pathname={pathname}>
                {children}
              </RouteGuard>
            </div>
          )}
        </main>

        <div className="print-hide contents">
          <BottomTabs user={user} pathname={pathname} onMore={() => setMobileNavOpen(true)} />
        </div>
      </div>

      {/* floating pieces never print */}
      <div className="print-hide contents">
        <ErrorBoundary name="plan-limit">
          <PlanLimitDialog />
        </ErrorBoundary>
        <ErrorBoundary name="command-palette">
          <CommandPalette open={searchOpen} onClose={() => setSearchOpen(false)} user={user} />
        </ErrorBoundary>
        <ErrorBoundary name="campaign-modal">
          <CampaignModal />
        </ErrorBoundary>
        <ErrorBoundary name="assistant-dock">
          <AssistantDock open={assistantOpen} onOpenChange={setAssistantOpen} />
        </ErrorBoundary>
        <ErrorBoundary name="install-hint">
          <InstallHint />
        </ErrorBoundary>
      </div>
    </div>
    </TourProvider>
  )
}

/** Phone tab bar (below lg): Home · Chats · Contacts · More (the drawer). */
function BottomTabs({ user, pathname, onMore }: { user: AuthUser | null; pathname: string; onMore: () => void }) {
  const entityQ = useEntityQuery()
  const { data: live } = useLive(entityQ)
  const tr = useT()
  const byHref = (href: string) => NAV_GROUPS.flatMap((g) => g.items).find((n) => n.href === href)
  const allTabs: { href: string; lbl: MessageKey; Icon: typeof Users; badge?: number }[] = [
    { href: HOME, lbl: 'shell.nav.home', Icon: TrendingUp },
    { href: '/chats', lbl: 'shell.nav.chats', Icon: MessageSquare, badge: live?.waiting_count ?? 0 },
    { href: '/contacts', lbl: 'shell.nav.contacts', Icon: Users },
  ]
  const tabs = allTabs.filter((t) => {
    const def = byHref(t.href)
    return !def || canSee(user, def)
  })

  return (
    <nav
      aria-label={tr('shell.sideNav.primaryTabs')}
      className="grid shrink-0 border-t border-line bg-surface pb-[env(safe-area-inset-bottom)] lg:hidden"
      style={{ gridTemplateColumns: `repeat(${tabs.length + 1}, minmax(0, 1fr))` }}
    >
      {tabs.map((t) => {
        const def = byHref(t.href)
        const active = def ? isActive(pathname, def) : pathname === t.href
        return (
          <Link
            key={t.href}
            href={t.href}
            aria-current={active ? 'page' : undefined}
            className={`relative flex flex-col items-center gap-1 border-t-2 pb-2.5 pt-2 text-[11px] ${
              active ? 'border-accent font-bold text-text-heading' : 'border-transparent text-text-mid'
            }`}
          >
            <span className="relative">
              <t.Icon size={19} strokeWidth={active ? 1.9 : 1.6} aria-hidden />
              {!!t.badge && (
                <span className="absolute -right-2.5 -top-1.5 min-w-[16px] rounded-full bg-primary px-1 text-center text-[9.5px] font-bold leading-[15px] text-on-primary">
                  {t.badge > 99 ? '99+' : t.badge}
                </span>
              )}
            </span>
            <span className="max-w-full truncate px-0.5">{tr(t.lbl)}</span>
          </Link>
        )
      })}
      <button
        type="button"
        onClick={onMore}
        className="flex flex-col items-center gap-1 border-t-2 border-transparent pb-2.5 pt-2 text-[11px] text-text-mid"
      >
        <Menu size={19} strokeWidth={1.6} aria-hidden />
        <span className="max-w-full truncate px-0.5">{tr('shell.nav.more')}</span>
      </button>
    </nav>
  )
}

/** Bare pages (login, help, the manual): let the document scroll while mounted. */
function PageScroll({ children }: { children: ReactNode }) {
  useEffect(() => {
    const root = document.documentElement
    root.classList.add('page-scroll')
    // a #anchor on first load (a manual guide link): jump once the page has drawn
    const id = decodeURIComponent(window.location.hash.slice(1))
    const timer = id
      ? window.setTimeout(() => document.getElementById(id)?.scrollIntoView({ block: 'start' }), 400)
      : undefined
    return () => {
      root.classList.remove('page-scroll')
      if (timer) window.clearTimeout(timer)
    }
  }, [])
  return <>{children}</>
}
