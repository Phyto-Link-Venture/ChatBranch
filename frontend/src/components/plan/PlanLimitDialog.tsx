'use client'

import { useEffect, useState } from 'react'
import Link from 'next/link'
import { Modal } from '@/components/ui/Modal'
import { Button } from '@/components/ui/Button'
import { useAccess } from '@/lib/useAccess'
import { useT } from '@/i18n'
import { PLAN_LIMIT_EVENT, type PlanLimitError } from '@/lib/planLimitEvent'

/**
 * The upgrade prompt: any dashboard call the server refuses with a plan limit
 * (402 code plan_limit — lib/auth's expireSessionOn401 raises the event) opens
 * this, with the server's own sentence and where to go next. Billing managers
 * get a link to the plans; everyone else is told who can upgrade.
 */
export function PlanLimitDialog() {
  const t = useT()
  const { can } = useAccess()
  const [hit, setHit] = useState<PlanLimitError | null>(null)

  useEffect(() => {
    const on = (e: Event) => setHit((e as CustomEvent<PlanLimitError>).detail)
    window.addEventListener(PLAN_LIMIT_EVENT, on)
    return () => window.removeEventListener(PLAN_LIMIT_EVENT, on)
  }, [])

  if (!hit) return null
  const manager = can('billing.manage')
  return (
    <Modal
      open
      onClose={() => setHit(null)}
      title={t('billing.limits.dialogTitle')}
      footer={
        <div className="flex justify-end gap-2">
          <Button variant="secondary" onClick={() => setHit(null)}>
            {t('common.actions.close')}
          </Button>
          {manager && (
            <Link href="/settings/billing" onClick={() => setHit(null)}>
              <Button variant="primary">{t('billing.limits.openBilling')}</Button>
            </Link>
          )}
        </div>
      }
    >
      <p className="text-[13px] text-text-high">{hit.detail}</p>
      <p className="mt-2 text-[12.5px] text-text-muted">
        {manager
          ? t('billing.limits.dialogManager', { entity: hit.limit.entity })
          : t('billing.limits.dialogHelp', { entity: hit.limit.entity })}
      </p>
    </Modal>
  )
}
