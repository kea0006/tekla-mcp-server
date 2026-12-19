namespace TeklaMcp.Core.Models;

/// <summary>
/// A trust session for mutating scripts (fork lot 1): the model and Tekla process it is bound to
/// and its lifetime. Never carries the token itself, except <see cref="TrustSessionResult.Token"/>
/// when the session is opened.
/// </summary>
public sealed class TrustSessionInfo
{
    /// <summary>Public id for logs and messages ("ts-" + 8 hex). Not the token.</summary>
    public string SessionId { get; set; } = "";
    public string ModelPath { get; set; } = "";
    public string ModelName { get; set; } = "";
    public int? TeklaPid { get; set; }
    public string? TeklaStartedAt { get; set; }
    public string OpenedAtUtc { get; set; } = "";
    public string ExpiresAtUtc { get; set; } = "";
    public int DurationMinutes { get; set; }
    public int MinutesLeft { get; set; }
    /// <summary>Script runs accepted under this session so far.</summary>
    public int Runs { get; set; }
    /// <summary>Session id this one replaced when it was opened, if any.</summary>
    public string? Replaced { get; set; }
}

/// <summary>Answer of tekla_open_trust_session / tekla_close_trust_session.</summary>
public sealed class TrustSessionResult
{
    public bool Success { get; set; }
    /// <summary>"open", "close" or "status".</summary>
    public string Operation { get; set; } = "";
    /// <summary>The secret to pass as trustSessionToken — returned ONLY when a session is opened.</summary>
    public string? Token { get; set; }
    public TrustSessionInfo? Session { get; set; }
    public string? JournalPath { get; set; }
    public string? Error { get; set; }
    public string? Guidance { get; set; }
}
