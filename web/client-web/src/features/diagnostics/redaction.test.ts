import { describe, expect, it } from 'vitest'
import { redactDiagnosticText } from './redaction'

describe('diagnostic text redaction', () => {
  it('redacts every credential from repeated Cookie and Set-Cookie headers', () => {
    const headers = [
      'Cookie: session=COOKIE_SESSION_SECRET; refresh=COOKIE_REFRESH_SECRET',
      'Set-Cookie: access=COOKIE_ACCESS_SECRET; Path=/; HttpOnly',
      'Set-Cookie: renewal=COOKIE_RENEWAL_SECRET; Secure',
    ].join('\r\n')

    const redacted = redactDiagnosticText(headers, Number.MAX_SAFE_INTEGER, true)

    expect(redacted).not.toContain('COOKIE_SESSION_SECRET')
    expect(redacted).not.toContain('COOKIE_REFRESH_SECRET')
    expect(redacted).not.toContain('COOKIE_ACCESS_SECRET')
    expect(redacted).not.toContain('COOKIE_RENEWAL_SECRET')
    expect([...redacted.matchAll(/\[已脱敏\]/g)]).toHaveLength(3)
  })

  it('redacts all Cookie and Set-Cookie JSON values while keeping valid JSON', () => {
    const cookieValue = ['session=JSON', 'COOKIE_SESSION', 'SECRET; refresh=JSON', 'COOKIE_REFRESH', 'SECRET'].join('_')
    const setCookieValue = ['access=JSON', 'SET_COOKIE', 'SECRET; Path=/; HttpOnly'].join('_')
    const headers = JSON.stringify({
      Cookie: cookieValue,
      'Set-Cookie': setCookieValue,
    }, null, 2)

    const redacted = redactDiagnosticText(headers, Number.MAX_SAFE_INTEGER, true)

    expect(redacted).not.toContain(cookieValue)
    expect(redacted).not.toContain(setCookieValue)
    expect(JSON.parse(redacted)).toEqual({
      Cookie: '[已脱敏]',
      'Set-Cookie': '[已脱敏]',
    })
  })
})
