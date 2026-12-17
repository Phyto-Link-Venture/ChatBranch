import { LegacyRedirect } from '@/components/shell/LegacyRedirect'

/** Email drafts became Message drafts (every channel) in 1.12.0; old links move on. */
export default function EmailDraftsRedirect() {
  return <LegacyRedirect to="/message-drafts" />
}
