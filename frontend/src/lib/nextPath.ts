/**
 * `?next=`: the page someone was trying to open before they had to sign in or
 * finish setting up their account (a deep link, or the Allow page an AI app
 * opened). It is carried through /login AND /account-setup, so neither step
 * loses it.
 */

const HOME = '/dashboard'

/**
 * The `next` in a query string, or the dashboard. Only ever a path on this site,
 * so the parameter cannot be turned into an open redirector: a browser reads both
 * `//host` and `/\host` as another site.
 */
export function nextFrom(search: string): string {
  const raw = new URLSearchParams(search).get('next') ?? ''
  return /^\/(?![/\\])/.test(raw) ? raw : HOME
}

/** `path` carrying `next`, left off when it is only the default. */
export function withNext(path: string, next: string): string {
  return next === HOME ? path : `${path}?next=${encodeURIComponent(next)}`
}
