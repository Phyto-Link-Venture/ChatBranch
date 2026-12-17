'use client'

import { Receipt } from 'lucide-react'
import { AreaPage } from '@/components/shell/AreaPage'
import { AiBill } from '@/components/billing/AiBill'
import { AiQuotas } from '@/components/billing/AiQuotas'
import { PlanUsageCard } from '@/components/plan/PlanUsageCard'
import { AiCredit } from '@/components/billing/AiCredit'
import { AiCreditTopup } from '@/components/billing/AiCreditTopup'
import { PlanSubscriptionCard } from '@/components/billing/PlanSubscriptionCard'
import { useT } from '@/i18n'

/** The AI usage bill — per company, per month (billing.view). */
export default function BillingPage() {
  const t = useT()
  return (
    <AreaPage title={t('shell.nav.aiBill')} eyebrow={t('shell.groups.review')} subtitle={t('billing.subtitle')} Icon={Receipt}>
      <div className="flex flex-col gap-4">
        {/* the monthly plan: pick, pay (Stripe), cancel, receipts — billing.topup; hides itself without it */}
        <PlanSubscriptionCard />
        {/* the company's plan and how much of it is used — nothing for a usage-billed company */}
        <div className="print:hidden">
          <PlanUsageCard />
        </div>
        <AiBill />
        {/* prepaid credit and the quotas are not part of the printed bill */}
        <div className="print:hidden">
          <AiCredit />
        </div>
        {/* buying credit (Stripe Checkout) — billing.topup; hides itself without it */}
        <div className="print:hidden">
          <AiCreditTopup />
        </div>
        <div className="print:hidden">
          <AiQuotas />
        </div>
      </div>
    </AreaPage>
  )
}
