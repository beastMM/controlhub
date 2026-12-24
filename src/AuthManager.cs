using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ControlHub
{
    /// <summary>
    /// Cryptographic session token authenticator with constant-time comparison,
    /// brute-force rate limiting, server-side HttpOnly session tracking, and instant token rotation.
    /// Ephemeral by design: tokens live strictly in memory and are never written to config files.
    /// </summary>
    public sealed class AuthManager
    {
        public const string SessionCookieName = "ch_session";
        private const int MaxFailuresPerWindow = 5;
        private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);

        private sealed class RateEntry
        {
            public List<DateTime> FailuresUtc = new List<DateTime>();
            public DateTime? LockedUntilUtc;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<string, DateTime> _sessions = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, RateEntry> _rateMap = new Dictionary<string, RateEntry>();
        private byte[] _masterTokenBytes;
        private string _masterTokenString;
        private DateTime _tokenCreatedUtc;

        public AuthManager()
        {
            RegenerateToken();
        }

        public string CurrentToken
        {
            get { lock (_lock) { return _masterTokenString; } }
        }

        public DateTime TokenCreatedUtc
        {
            get { lock (_lock) { return _tokenCreatedUtc; } }
        }

        public int ActiveSessionCount
        {
            get
            {
                lock (_lock)
                {
                    PurgeExpiredSessionsLocked(DateTime.UtcNow);
                    return _sessions.Count;
                }
            }
        }

        /// <summary>
        /// Generates a fresh 256-bit cryptographically random session token and revokes all active sessions.
        /// </summary>
        public string RegenerateToken()
        {
            string fresh = "ch_" + GenerateRandomBase64Url(32);
            byte[] bytes = Encoding.UTF8.GetBytes(fresh);

            lock (_lock)
            {
                _masterTokenString = fresh;
                _masterTokenBytes = bytes;
                _tokenCreatedUtc = DateTime.UtcNow;
                _sessions.Clear();
                _rateMap.Clear();
                return _masterTokenString;
            }
        }

        public bool TryAuthenticate(string candidateToken, string clientKey, out string sessionId, out int retryAfterSeconds, out string error)
        {
            sessionId = null;
            retryAfterSeconds = 0;
            error = null;
            string key = string.IsNullOrWhiteSpace(clientKey) ? "local" : clientKey;
            DateTime now = DateTime.UtcNow;

            lock (_lock)
            {
                RateEntry rate;
                if (!_rateMap.TryGetValue(key, out rate))
                {
                    rate = new RateEntry();
                    _rateMap[key] = rate;
                }

                if (rate.LockedUntilUtc.HasValue && now < rate.LockedUntilUtc.Value)
                {
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((rate.LockedUntilUtc.Value - now).TotalSeconds));
                    error = "Too many invalid attempts. Try again in " + retryAfterSeconds + "s.";
                    return false;
                }

                string trimmed = (candidateToken ?? "").Trim();
                byte[] candidateBytes = Encoding.UTF8.GetBytes(trimmed);

                if (trimmed.Length == 0 || !ConstantTimeEquals(candidateBytes, _masterTokenBytes))
                {
                    rate.FailuresUtc.RemoveAll(t => (now - t) > FailureWindow);
                    rate.FailuresUtc.Add(now);
                    if (rate.FailuresUtc.Count >= MaxFailuresPerWindow)
                    {
                        rate.LockedUntilUtc = now.Add(LockoutDuration);
                        rate.FailuresUtc.Clear();
                        retryAfterSeconds = (int)LockoutDuration.TotalSeconds;
                        error = "Too many invalid attempts. Locked for " + retryAfterSeconds + "s.";
                    }
                    else
                    {
                        error = "Invalid session token.";
                    }
                    return false;
                }

                // Success: reset rate limiter and mint an independent 256-bit session ID
                rate.FailuresUtc.Clear();
                rate.LockedUntilUtc = null;
                PurgeExpiredSessionsLocked(now);

                sessionId = GenerateRandomBase64Url(32);
                _sessions[sessionId] = now.Add(SessionLifetime);
                return true;
            }
        }

        public bool ValidateSessionId(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return false;
            DateTime now = DateTime.UtcNow;

            lock (_lock)
            {
                DateTime expires;
                if (!_sessions.TryGetValue(sessionId, out expires))
                    return false;
                if (now >= expires)
                {
                    _sessions.Remove(sessionId);
                    return false;
                }
                return true;
            }
        }

        public bool ValidateBearerToken(string bearerToken)
        {
            if (string.IsNullOrWhiteSpace(bearerToken)) return false;
            byte[] candidate = Encoding.UTF8.GetBytes(bearerToken.Trim());
            lock (_lock)
            {
                return ConstantTimeEquals(candidate, _masterTokenBytes);
            }
        }

        public void RevokeSession(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return;
            lock (_lock)
            {
                _sessions.Remove(sessionId);
            }
        }

        private void PurgeExpiredSessionsLocked(DateTime now)
        {
            var expired = _sessions.Where(kv => now >= kv.Value).Select(kv => kv.Key).ToList();
            foreach (string k in expired)
                _sessions.Remove(k);
        }

        public static bool ConstantTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null) return false;
            int diff = a.Length ^ b.Length;
            int min = Math.Min(a.Length, b.Length);
            for (int i = 0; i < min; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static string GenerateRandomBase64Url(int byteCount)
        {
            byte[] buf = new byte[byteCount];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(buf);
            }
            return Convert.ToBase64String(buf)
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');
        }

        public static bool RunSelfTests(out string report)
        {
            var lines = new List<string>();
            bool ok = true;

            void Assert(bool cond, string name)
            {
                lines.Add((cond ? "[PASS] " : "[FAIL] ") + name);
                if (!cond) ok = false;
            }

            var auth = new AuthManager();
            string tok1 = auth.CurrentToken;
            Assert(tok1.StartsWith("ch_") && tok1.Length >= 40, "256-bit token generated with ch_ prefix");

            // Valid login
            string sid; int retry; string err;
            bool okLogin = auth.TryAuthenticate(tok1, "test-client", out sid, out retry, out err);
            Assert(okLogin && !string.IsNullOrEmpty(sid) && auth.ValidateSessionId(sid), "Valid token creates verifiable session");

            // Invalid token rejected
            string badSid;
            bool badLogin = auth.TryAuthenticate("ch_wrong_token", "test-client", out badSid, out retry, out err);
            Assert(!badLogin && badSid == null, "Invalid token rejected");

            // Logout revokes session
            auth.RevokeSession(sid);
            Assert(!auth.ValidateSessionId(sid), "RevokeSession invalidates cookie immediately");

            // Token rotation invalidates previously valid sessions
            string sid2;
            auth.TryAuthenticate(tok1, "test-client", out sid2, out retry, out err);
            string tok2 = auth.RegenerateToken();
            Assert(tok2 != tok1 && !auth.ValidateSessionId(sid2) && !auth.ValidateBearerToken(tok1), "Token rotation invalidates all old sessions and old token");

            // Brute-force lockout after 5 failures
            for (int i = 0; i < 5; i++)
                auth.TryAuthenticate("bad_" + i, "attacker", out badSid, out retry, out err);
            bool blockedEvenWithValid = auth.TryAuthenticate(tok2, "attacker", out badSid, out retry, out err);
            Assert(!blockedEvenWithValid && retry > 0, "Rate limiter locks out brute-force client after 5 failures");

            report = string.Join(Environment.NewLine, lines);
            return ok;
        }
    }
}
