using System;
using System.Security.Cryptography;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Scripting;

/// <summary>
/// Session trust for mutating scripts (fork lot 1). Without it every mutating
/// <c>tekla_run_csharp</c> needs two calls — <c>tekla_check_csharp</c> then a run with
/// <c>expectedSha256</c> — even after the user gave a general go-ahead for one model. A trust
/// session records that go-ahead for ONE model in ONE Tekla process for a limited time, so a run
/// carrying the session token goes policy → compile → execute in one call.
///
/// What does NOT change: the syntax policy, the banned APIs, <c>allowMutations=true</c>, read-only
/// mode, the target check. A session ends by itself when it expires, when the open model is no
/// longer the one it was opened for, or when the Tekla process is not the same one (PID or start
/// time differs — i.e. Tekla was restarted). One session at a time; opening another replaces it.
/// In memory only: a server restart ends it.
/// </summary>
public sealed class TrustSessionStore
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromHours(2);
    public static readonly TimeSpan MinDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(8);

    private readonly object _gate = new object();
    private readonly Func<DateTime> _clock;
    private Session? _active;

    private sealed class Session
    {
        public string Token = "";
        public TrustSessionInfo Info = new TrustSessionInfo();
    }

    public TrustSessionStore(Func<DateTime>? clock = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Opens a session for <paramref name="target"/> (the model open NOW). Returns null and an
    /// error when the Tekla process cannot be identified — without a PID a restart could not be
    /// detected, so the session would be weaker than promised. Replaces any active session.
    /// </summary>
    public TrustSessionInfo? Open(WriteTarget target, TimeSpan? duration, out string? token, out string? error)
    {
        token = null;
        error = null;
        if (target == null || string.IsNullOrWhiteSpace(target.ModelPath))
        {
            error = "No model is open in the connected Tekla: a trust session is bound to one model.";
            return null;
        }
        if (target.TeklaPid == null)
        {
            error = "The Tekla process behind the connection could not be identified (" +
                    (string.IsNullOrWhiteSpace(target.Note) ? "no PID" : target.Note!.Trim()) +
                    "), so a Tekla restart could not be detected. No trust session was opened. Close the " +
                    "other Tekla instances, or keep using tekla_check_csharp + expectedSha256.";
            return null;
        }

        var span = duration ?? DefaultDuration;
        if (span < MinDuration) span = MinDuration;
        if (span > MaxDuration) span = MaxDuration;

        var now = _clock();
        var secret = NewToken();
        var info = new TrustSessionInfo
        {
            SessionId = "ts-" + ScriptEngine.ComputeCodeSha256(secret).Substring(0, 8),
            ModelPath = target.ModelPath,
            ModelName = target.ModelName,
            TeklaPid = target.TeklaPid,
            TeklaStartedAt = target.TeklaStartedAt,
            OpenedAtUtc = now.ToString("o"),
            ExpiresAtUtc = (now + span).ToString("o"),
            DurationMinutes = (int)Math.Round(span.TotalMinutes),
        };
        lock (_gate)
        {
            if (_active != null) info.Replaced = _active.Info.SessionId;
            _active = new Session { Token = secret, Info = info };
        }
        token = secret;
        return Copy(info, now);
    }

    /// <summary>
    /// Checks <paramref name="token"/> against the model open now. Returns the session, or null
    /// with an error saying why. An expired session, or one whose model or Tekla process changed,
    /// is ENDED here (a later call with the same token stays refused).
    /// </summary>
    public TrustSessionInfo? Validate(string? token, WriteTarget current, out string? error)
    {
        error = null;
        var t = (token ?? "").Trim();
        var now = _clock();
        lock (_gate)
        {
            if (t.Length == 0 || _active == null || !FixedEquals(_active.Token, t))
            {
                error = "Unknown trust session token (never opened, closed, replaced by a newer session, or " +
                        "lost on a server restart). Ask the user before opening a new session with " +
                        "tekla_open_trust_session, or use tekla_check_csharp + expectedSha256.";
                return null;
            }

            var info = _active.Info;
            string? reason = null;
            if (now >= DateTime.Parse(info.ExpiresAtUtc, null, System.Globalization.DateTimeStyles.RoundtripKind))
                reason = "it expired at " + info.ExpiresAtUtc + " (UTC)";
            else if (current == null || !ModelPaths.Same(info.ModelPath, current.ModelPath))
                reason = "it was opened for '" + info.ModelPath + "' but the connected Tekla now has '" +
                         (current?.ModelPath ?? "?") + "' open";
            else if (current.TeklaPid != info.TeklaPid)
                reason = "the Tekla process changed (PID " + info.TeklaPid + " at opening, now " +
                         (current.TeklaPid?.ToString() ?? "unidentified") + ") — Tekla was restarted or another instance answers";
            else if (!string.IsNullOrEmpty(info.TeklaStartedAt) && current.TeklaStartedAt != info.TeklaStartedAt)
                reason = "the Tekla process start time changed (" + info.TeklaStartedAt + " → " +
                         (current.TeklaStartedAt ?? "unknown") + ") — Tekla was restarted";

            if (reason != null)
            {
                _active = null;
                error = "Trust session " + info.SessionId + " has ended: " + reason + ". Nothing was compiled or " +
                        "executed. Ask the user whether to open a new session for the model open now, or use " +
                        "tekla_check_csharp + expectedSha256 for this run.";
                return null;
            }

            info.Runs++;
            return Copy(info, now);
        }
    }

    /// <summary>The active session (no token needed — it reveals none), or null.</summary>
    public TrustSessionInfo? Active()
    {
        var now = _clock();
        lock (_gate)
        {
            if (_active == null) return null;
            return Copy(_active.Info, now);
        }
    }

    /// <summary>Ends the active session. A token, when given, must match it.</summary>
    public TrustSessionInfo? Close(string? token, out string? error)
    {
        error = null;
        var t = (token ?? "").Trim();
        var now = _clock();
        lock (_gate)
        {
            if (_active == null)
            {
                error = "No trust session is open.";
                return null;
            }
            if (t.Length > 0 && !FixedEquals(_active.Token, t))
            {
                error = "That token does not name the open trust session (" + _active.Info.SessionId + "). " +
                        "Call again without a token to end the open session.";
                return null;
            }
            var info = Copy(_active.Info, now);
            _active = null;
            return info;
        }
    }

    private static TrustSessionInfo Copy(TrustSessionInfo s, DateTime now)
    {
        var expires = DateTime.Parse(s.ExpiresAtUtc, null, System.Globalization.DateTimeStyles.RoundtripKind);
        return new TrustSessionInfo
        {
            SessionId = s.SessionId,
            ModelPath = s.ModelPath,
            ModelName = s.ModelName,
            TeklaPid = s.TeklaPid,
            TeklaStartedAt = s.TeklaStartedAt,
            OpenedAtUtc = s.OpenedAtUtc,
            ExpiresAtUtc = s.ExpiresAtUtc,
            DurationMinutes = s.DurationMinutes,
            MinutesLeft = Math.Max(0, (int)Math.Floor((expires - now).TotalMinutes)),
            Runs = s.Runs,
            Replaced = s.Replaced,
        };
    }

    private static string NewToken()
    {
        var bytes = new byte[24];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        var sb = new System.Text.StringBuilder("trust-", 6 + bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    private static bool FixedEquals(string a, string b)
    {
        if (a.Length != b.Length) return false;
        var diff = 0;
        for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }
}
