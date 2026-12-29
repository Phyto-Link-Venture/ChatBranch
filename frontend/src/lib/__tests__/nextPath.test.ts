import { nextFrom, withNext } from '../nextPath'

const ALLOW = '/connect?request=abc123'

test('the Allow page survives login and account setup', () => {
  const login = withNext('/login', ALLOW)
  const setup = withNext('/account-setup', nextFrom(login.slice(login.indexOf('?'))))
  expect(setup).toBe('/account-setup?next=%2Fconnect%3Frequest%3Dabc123')
  expect(nextFrom(setup.slice(setup.indexOf('?')))).toBe(ALLOW)
})

test('without a next, the dashboard — and no parameter for it', () => {
  expect(nextFrom('')).toBe('/dashboard')
  expect(withNext('/account-setup', nextFrom(''))).toBe('/account-setup')
})

test.each(['https://evil.example', '//evil.example', '/\\evil.example', 'connect', 'javascript:alert(1)'])(
  'never leaves this site: %s',
  (raw) => expect(nextFrom(`?next=${encodeURIComponent(raw)}`)).toBe('/dashboard'),
)
