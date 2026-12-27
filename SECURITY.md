# Security Policy & Threat Model

Because ControlHub accesses low-level hardware monitoring and fan control registers via a signed kernel driver (`PawnIO`), its local HTTP control interface is designed with defense-in-depth against malicious web pages, local CSRF, DNS rebinding, and unauthorized access.

## Protections Implemented

1. **Loopback-Only Binding:** The HTTP server binds strictly to `http://127.0.0.1:<port>/` and never exposes any LAN or external interface.
2. **256-Bit Ephemeral Session Token:**
   - Generated freshly in memory on every startup using `RNGCryptoServiceProvider` (32 random bytes, Base64URL encoded with `ch_` prefix).
   - Never written to `config.json`, environment variables, or URL query parameters.
   - Verified using constant-time byte comparison (`AuthManager.ConstantTimeEquals`).
   - Instant rotation from either the tray menu or web UI immediately invalidates all active browser sessions.
3. **Brute-Force Rate Limiting:** 5 invalid authentication attempts within 60 seconds lock out further attempts for 60 seconds (`HTTP 429` + `Retry-After`).
4. **Hardened Sessions & Cookies:** Successful login mints a separate 256-bit server-side session ID stored in an `HttpOnly; SameSite=Strict; Path=/` cookie with 12-hour expiration.
5. **Anti-DNS-Rebinding & Anti-CSRF:**
   - Every request's `Host` header must match `127.0.0.1:<port>` or `localhost:<port>`.
   - Every `POST` request requires both a valid `Origin` (when sent) and the custom header `X-ControlHub-CSRF: 1`, with no `Access-Control-Allow-Origin` header emitted.
   - Strict security headers on all responses: `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, strict `Content-Security-Policy`, and `Cache-Control: no-store` on API routes.
6. **Input & Command Hardening:**
   - POST payloads are capped at 256 KB.
   - Static file serving canonicalizes paths against `webRoot` to block directory traversal.
   - External invocations (`powercfg.exe`, `MSIAfterburner.exe`) enforce strict allowlists (validated system GUIDs and integer slots `1..5`).
7. **Thermal Failsafes:**
   - Hard minimum PWM/DC floor for AIO pumps (`>= 50%`, customizable via `MinSafePct`) plus real-time **Pump Stall Guard** (automatic 100% boost and `+10%` anti-loop floor bump if a monitored pump drops below 300 RPM for 2 consecutive ticks).
   - Emergency 100% fan override if CPU, Board, or GPU temperatures exceed safety limits.
   - Automatic `SetDefault()` hardware handoff back to BIOS on clean exit or Windows shutdown.

## Reporting a Vulnerability

Please open a private security advisory or issue on GitHub with reproduction steps.
