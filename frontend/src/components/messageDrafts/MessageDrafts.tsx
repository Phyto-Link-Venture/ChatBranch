'use client'

import { useCallback, useEffect, useMemo, useState } from 'react'
import Link from 'next/link'
import { AlertCircle, CheckCircle2, History, Loader2, Pencil, Plus, RotateCcw, Send, Square, Trash2 } from 'lucide-react'
import { Advanced } from '@/components/ui/Advanced'
import { Button } from '@/components/ui/Button'
import { Card } from '@/components/ui/Card'
import { ChannelLogo, useChannelLabel } from '@/components/ui/ChannelLogo'
import { Modal } from '@/components/ui/Modal'
import { PageHeader } from '@/components/ui/PageHeader'
import { Select, type SelectOption } from '@/components/ui/Select'
import { API } from '@/lib/apiBase'
import { authHeaders, expireSessionOn401 } from '@/lib/auth'
import { useAccess } from '@/lib/useAccess'
import { useEntityQuery } from '@/lib/EntityContext'
import { useFormat, useT, type MessageKey } from '@/i18n'

/**
 * Message drafts — messages written ahead of time (by a person, an app or the AI), on
 * any channel (email, WhatsApp, SMS, Messenger, Telegram…), that wait here until a
 * person approves them.
 *
 * The page is built around one action: tick the drafts (or Select all), press
 * Approve and send, confirm. Approving puts them on the outbound queue, which sends
 * them one by one with each account's pacing and the channel's own rules; each row
 * then shows Sent or why it failed. Apps and AI tools can write drafts but never
 * approve them — the server refuses.
 */

type Status = 'draft' | 'queued' | 'sent' | 'failed'
type Tab = Status | 'all' | 'deleted'

interface DraftTemplate {
  name: string
  language: string
  variables: string[]
}

interface Draft {
  id: number
  channel: string
  to: string
  to_name: string
  subject: string
  body: string | null
  preview: string
  template: DraftTemplate | null
  label: string
  status: Status
  error: string
  version: number
  account_id: number | null
  account: string | null
  entity_name: string | null
  created_by: string
  created_source: string
  approved_by: string | null
  approved_at: string | null
  sent_at: string | null
  chat_url: string | null
  deleted_at: string | null
  created_at: string
  updated_at: string
}

interface Account {
  id: number
  name: string
  channel: string
  from: string
}

interface ListResponse {
  drafts: Draft[]
  total: number
  counts: Record<Status | 'deleted', number>
  labels: string[]
  channels: string[]
  draft_channels: string[]
  accounts: Account[]
  can_approve: boolean
}

interface Version {
  version: number
  channel: string
  to: string
  to_name: string
  subject: string
  body: string
  template: DraftTemplate | null
  label: string
  account_id: number | null
  edited_by: string
  note: string
  created_at: string
}

interface ApproveResult {
  queued: number
  refused: number
  results: { id: number; ok: boolean; code: string; detail: string; sent_as?: string | null }[]
}

const TABS: Tab[] = ['draft', 'queued', 'sent', 'failed', 'all', 'deleted']
const LIST_LIMIT = 500

async function call<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(`${API}${path}`, {
    ...init,
    headers: { ...authHeaders(), ...(init?.body ? { 'Content-Type': 'application/json' } : {}) },
  })
  if (expireSessionOn401(res)) throw new Error('signed out')
  const data = (await res.json().catch(() => ({}))) as T & { detail?: string }
  if (!res.ok) throw new Error((data as { detail?: string }).detail || `HTTP ${res.status}`)
  return data
}

const approvable = (d: Draft) => !d.deleted_at && (d.status === 'draft' || d.status === 'failed')

export function MessageDrafts() {
  const t = useT()
  const f = useFormat()
  const { ready, can } = useAccess()
  const entity = useEntityQuery()
  const channelName = useChannelLabel()
  const mayWrite = ready && can('chats.send')

  const [tab, setTab] = useState<Tab>('draft')
  const [search, setSearch] = useState('')
  const [query, setQuery] = useState('')
  const [label, setLabel] = useState('')
  const [channel, setChannel] = useState('')
  const [mailboxFilter, setMailboxFilter] = useState('')
  const [data, setData] = useState<ListResponse | null>(null)
  const [error, setError] = useState('')
  const [selected, setSelected] = useState<Set<number>>(new Set())
  const [busy, setBusy] = useState(false)
  const [confirmOpen, setConfirmOpen] = useState(false)
  const [result, setResult] = useState<ApproveResult | null>(null)
  const [editing, setEditing] = useState<Draft | 'new' | null>(null)
  const [historyOf, setHistoryOf] = useState<Draft | null>(null)

  // the search box settles for 300 ms before it asks the server
  useEffect(() => {
    const timer = setTimeout(() => setQuery(search.trim()), 300)
    return () => clearTimeout(timer)
  }, [search])

  const load = useCallback(async () => {
    try {
      const params = new URLSearchParams(entity)
      if (tab === 'deleted') params.set('deleted', 'true')
      else params.set('status', tab)
      if (query) params.set('q', query)
      if (label) params.set('label', label)
      if (channel) params.set('channel', channel)
      if (mailboxFilter) params.set('account_id', mailboxFilter)
      params.set('limit', String(LIST_LIMIT))
      const next = await call<ListResponse>(`/message-drafts?${params}`)
      setData(next)
      // keep only selections that are still on screen and still approvable
      setSelected((prev) => {
        const ok = new Set(next.drafts.filter(approvable).map((d) => d.id))
        return new Set([...prev].filter((id) => ok.has(id)))
      })
      setError('')
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
      setData((d) => d ?? { drafts: [], total: 0, counts: { draft: 0, queued: 0, sent: 0, failed: 0, deleted: 0 }, labels: [], channels: [], draft_channels: [], accounts: [], can_approve: false })
    }
  }, [entity, tab, query, label, channel, mailboxFilter])

  useEffect(() => {
    void load()
  }, [load])

  // while messages are on their way, refresh so each row turns Sent (or Failed) by itself
  const sending = (data?.counts.queued ?? 0) > 0
  useEffect(() => {
    if (!sending) return
    const timer = setInterval(() => void load(), 8000)
    return () => clearInterval(timer)
  }, [sending, load])

  const drafts = useMemo(() => data?.drafts ?? [], [data])
  const selectable = useMemo(() => drafts.filter(approvable), [drafts])
  const canApprove = !!data?.can_approve
  const chosen = drafts.filter((d) => selected.has(d.id))

  const toggle = (id: number) =>
    setSelected((prev) => {
      const next = new Set(prev)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })

  const approve = async () => {
    setBusy(true)
    setError('')
    try {
      const res = await call<ApproveResult>('/message-drafts/approve', {
        method: 'POST',
        body: JSON.stringify({ ids: chosen.map((d) => d.id) }),
      })
      setResult(res)
      setSelected(new Set())
      setConfirmOpen(false)
      await load()
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
      setConfirmOpen(false)
    } finally {
      setBusy(false)
    }
  }

  const act = async (path: string, method: string) => {
    setBusy(true)
    setError('')
    try {
      await call(path, { method })
      await load()
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    } finally {
      setBusy(false)
    }
  }

  const remove = (d: Draft) => {
    if (!window.confirm(t('messageDrafts.deleteConfirm'))) return
    void act(`/message-drafts/${d.id}`, 'DELETE')
  }

  const mailboxOptions: SelectOption[] = [
    { value: '', label: t('messageDrafts.filters.anyMailbox') },
    ...(data?.accounts ?? [])
      .filter((m) => !channel || m.channel === channel)
      .map((m) => ({ value: String(m.id), label: m.name, hint: `${channelName(m.channel)} · ${m.from}` })),
  ]
  const channelOptions: SelectOption[] = [
    { value: '', label: t('messageDrafts.filters.allChannels') },
    ...(data?.channels ?? []).map((c) => ({ value: c, label: channelName(c) })),
  ]
  const labelOptions: SelectOption[] = [
    { value: '', label: t('messageDrafts.filters.allLabels') },
    ...(data?.labels ?? []).map((l) => ({ value: l, label: l })),
  ]

  const sourceText = (d: Draft) =>
    d.created_source === 'mcp'
      ? t('messageDrafts.viaMcp')
      : d.created_source === 'assistant'
        ? t('messageDrafts.viaAssistant')
        : d.created_source === 'api'
          ? t('messageDrafts.viaApi')
          : ''

  const confirmMailboxes = Array.from(
    new Set(chosen.map((d) => `${channelName(d.channel)}: ${d.account ?? t('messageDrafts.confirm.autoMailbox')}`)),
  )
  const confirmBatches = Array.from(new Set(chosen.map((d) => d.label).filter(Boolean)))

  return (
    <div className="flex flex-col gap-4">
      <PageHeader
        title={t('messageDrafts.title')}
        subtitle={t('messageDrafts.subtitle')}
        actions={
          mayWrite && (
            <Button size="sm" variant="secondary" onClick={() => setEditing('new')}>
              <Plus size={13} aria-hidden /> {t('messageDrafts.newDraft')}
            </Button>
          )
        }
      />

      {data && data.accounts.length === 0 && (
        <div className="flex items-start gap-2 rounded-lg border border-amber/30 bg-amber/10 px-3 py-2 text-[12.5px] text-[color:var(--amber-ink)]">
          <AlertCircle size={14} className="mt-0.5 shrink-0" aria-hidden />
          <span>
            {t('messageDrafts.noMailbox')}{' '}
            <Link href="/channels" className="underline">
              {t('shell.nav.channels')}
            </Link>
          </span>
        </div>
      )}

      {error && !confirmOpen && (
        <div role="alert" className="flex items-start gap-2 rounded-lg border border-red/25 bg-red/10 px-3 py-2 text-[12.5px] text-[color:var(--red-ink)]">
          <AlertCircle size={14} className="mt-0.5 shrink-0" aria-hidden /> {error}
        </div>
      )}

      {result && (
        <Card className="p-4">
          <div className="flex items-start gap-2">
            <CheckCircle2 size={16} className="mt-0.5 shrink-0 text-[color:var(--green-ink)]" aria-hidden />
            <div className="min-w-0 flex-1 text-[13px] text-text-high">
              {result.queued > 0 && <p>{t('messageDrafts.result.queued', { count: result.queued })}</p>}
              {result.refused > 0 && (
                <>
                  <p className="mt-1 text-[color:var(--red-ink)]">{t('messageDrafts.result.refused', { count: result.refused })}</p>
                  <ul className="mt-1 list-disc pl-5 text-[12.5px] text-text-mid">
                    {result.results
                      .filter((r) => !r.ok)
                      .map((r) => (
                        <li key={r.id}>
                          {drafts.find((d) => d.id === r.id)?.to ?? `#${r.id}`}: {r.detail}
                        </li>
                      ))}
                  </ul>
                </>
              )}
            </div>
            <Button variant="ghost" size="sm" onClick={() => setResult(null)}>
              {t('common.actions.close')}
            </Button>
          </div>
        </Card>
      )}

      <Card data-tour="message-drafts-filters" className="p-0">
        <div className="flex flex-wrap gap-1 border-b border-line px-3 pt-3">
          {TABS.map((k) => {
            const n = k === 'all' ? null : data?.counts[k as Status | 'deleted']
            return (
              <button
                key={k}
                type="button"
                onClick={() => setTab(k)}
                className={`-mb-px border-b-2 px-3 pb-2 text-[12.5px] font-semibold transition-colors ${
                  tab === k ? 'border-text-primary text-text-high' : 'border-transparent text-text-muted hover:text-text-high'
                }`}
              >
                {t(`messageDrafts.status.${k}` as MessageKey)}
                {n != null && n > 0 && <span className="ml-1 text-text-faint">{f.number(n)}</span>}
              </button>
            )
          })}
        </div>
        <div className="flex flex-wrap items-center gap-2 px-3 py-3">
          <input
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            placeholder={t('messageDrafts.filters.search')}
            aria-label={t('messageDrafts.filters.search')}
            className="w-full max-w-[260px] rounded-lg border border-line-strong bg-card px-3 py-1.5 text-[12.5px] text-text-primary outline-none placeholder:text-text-faint focus:border-text-primary"
          />
          {(data?.channels.length ?? 0) > 1 && (
            <Select value={channel} onChange={(v) => { setChannel(v); setMailboxFilter('') }} options={channelOptions} size="sm" ariaLabel={t('messageDrafts.filters.channel')} className="w-[180px]" />
          )}
          {(data?.labels.length ?? 0) > 0 && (
            <Select value={label} onChange={setLabel} options={labelOptions} size="sm" ariaLabel={t('messageDrafts.filters.label')} className="w-[200px]" />
          )}
          {(data?.accounts.length ?? 0) > 1 && (
            <Select value={mailboxFilter} onChange={setMailboxFilter} options={mailboxOptions} size="sm" ariaLabel={t('messageDrafts.filters.mailbox')} className="w-[220px]" />
          )}
        </div>

        {/* the approve bar: what is ticked, and the one button that sends */}
        {canApprove && selectable.length > 0 && (
          <div data-tour="message-drafts-approve" className="flex flex-wrap items-center gap-2 border-t border-line bg-fill-subtle px-3 py-2">
            <label className="flex items-center gap-2 text-[12.5px] text-text-high">
              <input
                type="checkbox"
                checked={selected.size > 0 && selected.size === selectable.length}
                ref={(el) => {
                  if (el) el.indeterminate = selected.size > 0 && selected.size < selectable.length
                }}
                onChange={(e) => setSelected(e.target.checked ? new Set(selectable.map((d) => d.id)) : new Set())}
              />
              {selected.size > 0
                ? t('messageDrafts.selected', { count: selected.size })
                : t('messageDrafts.selectAll', { count: selectable.length })}
            </label>
            {selected.size > 0 && (
              <Button variant="ghost" size="sm" onClick={() => setSelected(new Set())}>
                {t('messageDrafts.clear')}
              </Button>
            )}
            <Button className="ml-auto" size="sm" disabled={selected.size === 0 || busy} onClick={() => { setError(''); setConfirmOpen(true) }}>
              <Send size={13} aria-hidden />
              {selected.size > 0 ? t('messageDrafts.approveCount', { count: selected.size }) : t('messageDrafts.approve')}
            </Button>
          </div>
        )}
        {!canApprove && data && selectable.length > 0 && (
          <p className="border-t border-line px-3 py-2 text-[12px] text-text-muted">{t('messageDrafts.noApprove')}</p>
        )}

        {data === null ? (
          <div className="flex items-center justify-center gap-2 py-12 text-[12.5px] text-text-muted">
            <Loader2 size={14} className="animate-spin" aria-hidden /> {t('common.status.loading')}
          </div>
        ) : drafts.length === 0 ? (
          <p className="border-t border-line px-4 py-12 text-center text-[12.5px] text-text-muted">
            {query || label || channel || mailboxFilter ? t('messageDrafts.noMatches') : t('messageDrafts.empty')}
          </p>
        ) : (
          <ul className="divide-y divide-line border-t border-line">
            {drafts.map((d) => (
              <li key={d.id} className="flex items-start gap-3 px-3 py-3">
                {canApprove && (
                  <input
                    type="checkbox"
                    className="mt-1"
                    aria-label={d.to}
                    disabled={!approvable(d)}
                    checked={selected.has(d.id)}
                    onChange={() => toggle(d.id)}
                  />
                )}
                <div className="min-w-0 flex-1">
                  <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
                    <ChannelLogo channel={d.channel} size={15} />
                    <span className="truncate text-[13.5px] font-semibold text-text-high">
                      {d.to_name ? `${d.to_name} · ` : ''}
                      {d.to}
                    </span>
                    <StatusBadge status={d.deleted_at ? 'deleted' : d.status} />
                    {d.label && <span className="rounded bg-fill px-1.5 py-0.5 text-[11px] text-text-mid">{d.label}</span>}
                  </div>
                  {d.subject && <div className="mt-0.5 truncate text-[13px] text-text-high">{d.subject}</div>}
                  <div className="mt-0.5 line-clamp-2 text-[12px] text-text-muted">{d.preview}</div>
                  {d.template && (
                    <div className="mt-0.5 text-[11.5px] text-text-mid">
                      {t('messageDrafts.templateLine', { name: d.template.name })}
                    </div>
                  )}
                  {d.error && d.status === 'failed' && (
                    <div className="mt-1 text-[12px] text-[color:var(--red-ink)]">{d.error}</div>
                  )}
                  <div className="mt-1 text-[11.5px] text-text-faint">
                    {t('messageDrafts.by', { who: d.created_by || '—' })} {sourceText(d)}
                    {' · '}
                    {f.relative(d.created_at)}
                    {d.account && ` · ${d.account}`}
                    {d.entity_name && ` · ${d.entity_name}`}
                    {d.version > 1 && ` · ${t('messageDrafts.version', { n: d.version })}`}
                    {d.approved_by && d.approved_at && ` · ${t('messageDrafts.approvedBy', { who: d.approved_by, when: f.relative(d.approved_at) })}`}
                    {d.sent_at && ` · ${t('messageDrafts.sentWhen', { when: f.relative(d.sent_at) })}`}
                  </div>
                </div>
                <div className="flex shrink-0 flex-wrap justify-end gap-1">
                  {d.chat_url && d.status !== 'draft' && (
                    <Link href={d.chat_url} className="inline-flex items-center rounded-lg px-2 py-1 text-[12px] font-semibold text-text-mid hover:bg-fill">
                      {t('messageDrafts.openChat')}
                    </Link>
                  )}
                  {mayWrite && !d.deleted_at && approvable(d) && (
                    <Button variant="ghost" size="sm" onClick={() => setEditing(d)}>
                      <Pencil size={13} aria-hidden /> {t('messageDrafts.edit')}
                    </Button>
                  )}
                  <Button variant="ghost" size="sm" onClick={() => setHistoryOf(d)}>
                    <History size={13} aria-hidden /> {t('messageDrafts.history')}
                  </Button>
                  {mayWrite && d.status === 'queued' && !d.deleted_at && (
                    <Button variant="ghost" size="sm" disabled={busy} onClick={() => void act(`/message-drafts/${d.id}/unqueue`, 'POST')}>
                      <Square size={13} aria-hidden /> {t('messageDrafts.stop')}
                    </Button>
                  )}
                  {mayWrite && !d.deleted_at && d.status !== 'queued' && (
                    <Button variant="ghost" size="sm" disabled={busy} onClick={() => remove(d)}>
                      <Trash2 size={13} aria-hidden /> {t('common.actions.delete')}
                    </Button>
                  )}
                  {mayWrite && d.deleted_at && (
                    <Button variant="ghost" size="sm" disabled={busy} onClick={() => void act(`/message-drafts/${d.id}/restore`, 'POST')}>
                      <RotateCcw size={13} aria-hidden /> {t('messageDrafts.restore')}
                    </Button>
                  )}
                </div>
              </li>
            ))}
          </ul>
        )}
      </Card>

      <Modal
        open={confirmOpen}
        onClose={() => !busy && setConfirmOpen(false)}
        title={t('messageDrafts.confirm.title', { count: chosen.length })}
        size="sm"
        footer={
          <>
            <Button variant="secondary" disabled={busy} onClick={() => setConfirmOpen(false)}>
              {t('common.actions.cancel')}
            </Button>
            <Button disabled={busy || chosen.length === 0} onClick={() => void approve()}>
              {busy ? <Loader2 size={13} className="animate-spin" aria-hidden /> : <Send size={13} aria-hidden />}
              {t('messageDrafts.confirm.go')}
            </Button>
          </>
        }
      >
        {error && (
          <div role="alert" className="mb-3 rounded-lg border border-red/25 bg-red/10 px-3 py-2 text-[12.5px] text-[color:var(--red-ink)]">
            {error}
          </div>
        )}
        <p className="text-[13px] leading-relaxed text-text-mid">{t('messageDrafts.confirm.body')}</p>
        <p className="mt-3 text-[12.5px] text-text-high">{t('messageDrafts.confirm.mailboxes', { list: confirmMailboxes.join(', ') })}</p>
        {confirmBatches.length > 0 && (
          <p className="mt-1 text-[12.5px] text-text-high">{t('messageDrafts.confirm.batches', { list: confirmBatches.join(', ') })}</p>
        )}
      </Modal>

      {editing && (
        <DraftEditor
          draft={editing === 'new' ? null : editing}
          accounts={data?.accounts ?? []}
          channels={data?.draft_channels ?? []}
          onClose={() => setEditing(null)}
          onSaved={() => {
            setEditing(null)
            void load()
          }}
        />
      )}
      {historyOf && (
        <DraftHistory
          draft={historyOf}
          mayRevert={mayWrite && approvable(historyOf)}
          onClose={() => setHistoryOf(null)}
          onReverted={() => {
            setHistoryOf(null)
            void load()
          }}
        />
      )}
    </div>
  )
}

function StatusBadge({ status }: { status: Status | 'deleted' }) {
  const t = useT()
  const tone =
    status === 'sent'
      ? 'bg-green/10 text-[color:var(--green-ink)]'
      : status === 'failed'
        ? 'bg-red/10 text-[color:var(--red-ink)]'
        : status === 'queued'
          ? 'bg-blue/10 text-[color:var(--blue-ink)]'
          : 'bg-fill text-text-mid'
  return (
    <span className={`rounded px-1.5 py-0.5 text-[11px] font-semibold ${tone}`}>
      {t(`messageDrafts.badge.${status}` as MessageKey)}
    </span>
  )
}

/** Write a new draft or change one. Nothing here sends. */
function DraftEditor({
  draft,
  accounts,
  channels,
  onClose,
  onSaved,
}: {
  draft: Draft | null
  accounts: Account[]
  channels: string[]
  onClose: () => void
  onSaved: () => void
}) {
  const t = useT()
  const channelName = useChannelLabel()
  const [channel, setChannel] = useState(draft?.channel ?? 'email')
  const [to, setTo] = useState(draft?.to ?? '')
  const [name, setName] = useState(draft?.to_name ?? '')
  const [subject, setSubject] = useState(draft?.subject ?? '')
  const [body, setBody] = useState(draft?.body ?? '')
  const [label, setLabel] = useState(draft?.label ?? '')
  const [account, setAccount] = useState(draft?.account_id ? String(draft.account_id) : '')
  const [templateName, setTemplateName] = useState(draft?.template?.name ?? '')
  const [templateLanguage, setTemplateLanguage] = useState(draft?.template?.language ?? '')
  const [templateVars, setTemplateVars] = useState((draft?.template?.variables ?? []).join('\n'))
  const [loading, setLoading] = useState(!!draft)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')

  const email = channel === 'email'
  const whatsapp = channel === 'whatsapp'
  // website chat has no address: a draft reaches it only from an existing conversation
  const choosable = channels.filter((c) => c !== 'website' || draft?.channel === 'website')
  const channelAccounts = accounts.filter((a) => a.channel === channel)

  // the list carries only a preview: read the full text before editing
  useEffect(() => {
    if (!draft) return
    let live = true
    call<{ draft: Draft }>(`/message-drafts/${draft.id}`)
      .then((r) => {
        if (live) setBody(r.draft.body ?? '')
      })
      .catch((e) => live && setError(e instanceof Error ? e.message : String(e)))
      .finally(() => live && setLoading(false))
    return () => {
      live = false
    }
  }, [draft])

  const changeChannel = (next: string) => {
    if (next === channel) return
    setChannel(next)
    // an account belongs to one channel, and the old address rarely fits the new one
    setAccount('')
    if (draft && next !== draft.channel) setTo('')
  }

  const save = async () => {
    setSaving(true)
    setError('')
    try {
      const vars = templateVars.split('\n').map((v) => v.trim()).filter(Boolean)
      const payload: Record<string, unknown> = {
        channel,
        to_name: name.trim(),
        body,
        label: label.trim(),
        account_id: account ? Number(account) : null,
      }
      // a draft written for an existing conversation keeps it unless the recipient changed
      if (!draft || to.trim() !== draft.to || channel !== draft.channel) payload.to = to.trim()
      if (email) payload.subject = subject.trim()
      if (whatsapp) {
        payload.template = templateName.trim()
          ? { name: templateName.trim(), language: templateLanguage.trim(), variables: vars }
          : null
      }
      if (draft) {
        await call(`/message-drafts/${draft.id}`, { method: 'PATCH', body: JSON.stringify(payload) })
      } else {
        const res = await call<{ created: unknown[]; errors: { detail: string }[] }>('/message-drafts', {
          method: 'POST',
          body: JSON.stringify(payload),
        })
        if (res.errors?.length) throw new Error(res.errors[0].detail)
      }
      onSaved()
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    } finally {
      setSaving(false)
    }
  }

  const input =
    'w-full rounded-lg border border-line-strong bg-card px-3 py-2 text-[13px] text-text-primary outline-none placeholder:text-text-faint focus:border-text-primary'
  const toLabel = email
    ? t('messageDrafts.toEmail')
    : channel === 'whatsapp' || channel === 'sms'
      ? t('messageDrafts.toPhone')
      : t('messageDrafts.toChat', { channel: channelName(channel) })
  const templateCount = (templateName.trim() ? 1 : 0) + (account ? 1 : 0)

  return (
    <Modal
      open
      onClose={onClose}
      title={draft ? t('messageDrafts.edit') : t('messageDrafts.newDraft')}
      size="lg"
      closeOnScrim={false}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} disabled={saving}>
            {t('common.actions.cancel')}
          </Button>
          <Button onClick={() => void save()} disabled={saving || loading}>
            {saving && <Loader2 size={13} className="animate-spin" aria-hidden />}
            {t('messageDrafts.save')}
          </Button>
        </>
      }
    >
      {error && (
        <div role="alert" className="mb-3 rounded-lg border border-red/25 bg-red/10 px-3 py-2 text-[12.5px] text-[color:var(--red-ink)]">
          {error}
        </div>
      )}
      <div className="grid gap-3 sm:grid-cols-3">
        <div className="flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
          {t('messageDrafts.channel')}
          <Select
            value={channel}
            onChange={changeChannel}
            ariaLabel={t('messageDrafts.channel')}
            options={choosable.map((c) => ({ value: c, label: channelName(c) }))}
          />
        </div>
        <label className="flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
          {toLabel}
          <input
            className={input}
            type={email ? 'email' : 'text'}
            inputMode={channel === 'whatsapp' || channel === 'sms' ? 'tel' : undefined}
            value={to}
            disabled={channel === 'website'}
            onChange={(e) => setTo(e.target.value)}
          />
        </label>
        <label className="flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
          {t('messageDrafts.toName')}
          <input className={input} value={name} onChange={(e) => setName(e.target.value)} />
        </label>
      </div>
      {email && (
        <label className="mt-3 flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
          {t('messageDrafts.subject')}
          <input className={input} value={subject} onChange={(e) => setSubject(e.target.value)} />
        </label>
      )}
      <label className="mt-3 flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
        {t('messageDrafts.body')}
        <textarea
          className={`${input} ${email ? 'min-h-[220px]' : 'min-h-[140px]'} font-normal leading-relaxed`}
          value={loading ? t('common.status.loading') : body}
          disabled={loading}
          onChange={(e) => setBody(e.target.value)}
        />
      </label>
      <label className="mt-3 flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
        {t('messageDrafts.label')}
        <input className={input} value={label} onChange={(e) => setLabel(e.target.value)} />
        <span className="font-normal text-text-faint">{t('messageDrafts.labelHint')}</span>
      </label>
      <Advanced count={templateCount} forceOpen={!!templateName.trim()} className="mt-3">
        <div className="flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
          {t('messageDrafts.mailbox')}
          <Select
            value={account}
            onChange={setAccount}
            ariaLabel={t('messageDrafts.mailbox')}
            options={[
              { value: '', label: t('messageDrafts.mailboxAuto') },
              ...channelAccounts.map((m) => ({ value: String(m.id), label: m.name, hint: m.from })),
            ]}
          />
        </div>
        {whatsapp && (
          <div className="mt-3 flex flex-col gap-2">
            <p className="text-[12px] text-text-muted">{t('messageDrafts.templateHint')}</p>
            <div className="grid gap-3 sm:grid-cols-2">
              <label className="flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
                {t('messageDrafts.templateName')}
                <input className={input} value={templateName} onChange={(e) => setTemplateName(e.target.value)} />
              </label>
              <label className="flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
                {t('messageDrafts.templateLanguage')}
                <input className={input} value={templateLanguage} placeholder="en" onChange={(e) => setTemplateLanguage(e.target.value)} />
              </label>
            </div>
            <label className="flex flex-col gap-1 text-[12px] font-semibold text-text-mid">
              {t('messageDrafts.templateVariables')}
              <textarea className={`${input} min-h-[70px] font-normal`} value={templateVars} onChange={(e) => setTemplateVars(e.target.value)} />
            </label>
          </div>
        )}
      </Advanced>
    </Modal>
  )
}

/** Every saved version of a draft, what changed in each, and going back to one. */
function DraftHistory({
  draft,
  mayRevert,
  onClose,
  onReverted,
}: {
  draft: Draft
  mayRevert: boolean
  onClose: () => void
  onReverted: () => void
}) {
  const t = useT()
  const f = useFormat()
  const [versions, setVersions] = useState<Version[] | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    let live = true
    call<{ versions: Version[] }>(`/message-drafts/${draft.id}`)
      .then((r) => live && setVersions(r.versions))
      .catch((e) => live && setError(e instanceof Error ? e.message : String(e)))
    return () => {
      live = false
    }
  }, [draft.id])

  const revert = async (version: number) => {
    setBusy(true)
    setError('')
    try {
      await call(`/message-drafts/${draft.id}/revert`, { method: 'POST', body: JSON.stringify({ version }) })
      onReverted()
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    } finally {
      setBusy(false)
    }
  }

  const changed = (v: Version, prev: Version | undefined): string[] => {
    if (!prev) return []
    const out: string[] = []
    if (v.channel !== prev.channel) out.push(t('messageDrafts.fields.channel'))
    if (v.to !== prev.to || v.to_name !== prev.to_name) out.push(t('messageDrafts.fields.to'))
    if (v.subject !== prev.subject) out.push(t('messageDrafts.fields.subject'))
    if (v.body !== prev.body) out.push(t('messageDrafts.fields.body'))
    if ((v.template?.name ?? '') !== (prev.template?.name ?? '')
      || (v.template?.variables ?? []).join('|') !== (prev.template?.variables ?? []).join('|'))
      out.push(t('messageDrafts.fields.template'))
    if (v.label !== prev.label) out.push(t('messageDrafts.fields.label'))
    if (v.account_id !== prev.account_id) out.push(t('messageDrafts.fields.mailbox'))
    return out
  }

  const noteText = (note: string) =>
    note === 'created' ? t('messageDrafts.historyNote.created') : note === 'edited' ? t('messageDrafts.historyNote.edited') : note

  return (
    <Modal open onClose={onClose} title={t('messageDrafts.historyTitle')} subtitle={`${draft.to}${draft.subject ? ` · ${draft.subject}` : ''}`} size="lg">
      {error && (
        <div role="alert" className="mb-3 rounded-lg border border-red/25 bg-red/10 px-3 py-2 text-[12.5px] text-[color:var(--red-ink)]">
          {error}
        </div>
      )}
      {versions === null ? (
        <div className="flex items-center gap-2 py-6 text-[12.5px] text-text-muted">
          <Loader2 size={14} className="animate-spin" aria-hidden /> {t('common.status.loading')}
        </div>
      ) : (
        <ol className="flex flex-col gap-3">
          {versions.map((v, i) => {
            const prev = versions[i + 1]
            const diff = changed(v, prev)
            const current = v.version === draft.version
            return (
              <li key={v.version} className="rounded-lg border border-line p-3">
                <div className="flex flex-wrap items-center gap-2 text-[12.5px]">
                  <span className="font-semibold text-text-high">{t('messageDrafts.version', { n: v.version })}</span>
                  {current && <span className="rounded bg-fill px-1.5 py-0.5 text-[11px] text-text-mid">{t('messageDrafts.historyCurrent')}</span>}
                  <span className="text-text-muted">
                    {noteText(v.note)} · {v.edited_by || '—'} · {f.dateTime(v.created_at)}
                  </span>
                  {mayRevert && !current && (
                    <Button className="ml-auto" variant="ghost" size="sm" disabled={busy} onClick={() => void revert(v.version)}>
                      <RotateCcw size={13} aria-hidden /> {t('messageDrafts.historyRevert')}
                    </Button>
                  )}
                </div>
                {diff.length > 0 && (
                  <p className="mt-1 text-[12px] text-[color:var(--amber-ink)]">{t('messageDrafts.historyChanged', { fields: diff.join(', ') })}</p>
                )}
                <p className="mt-2 flex items-center gap-1.5 text-[12.5px] text-text-high">
                  <ChannelLogo channel={v.channel} size={13} />
                  {v.to_name ? `${v.to_name} · ` : ''}
                  {v.to}
                </p>
                {v.subject && <p className="text-[12.5px] font-semibold text-text-high">{v.subject}</p>}
                {v.template && <p className="text-[12px] text-text-mid">{t('messageDrafts.templateLine', { name: v.template.name })}</p>}
                <pre className="mt-1 max-h-[180px] overflow-auto whitespace-pre-wrap font-sans text-[12.5px] leading-relaxed text-text-mid">{v.body}</pre>
              </li>
            )
          })}
        </ol>
      )}
    </Modal>
  )
}
