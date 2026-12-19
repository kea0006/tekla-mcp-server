using System;
using System.IO;

namespace TeklaMcp.Scripting;

/// <summary>
/// Append-only journal of trust-session events (open, run, refusal, close) in
/// <c>%LOCALAPPDATA%\TeklaMcp\trust-sessions.log</c>: one line per event with the session id
/// (never the token), the model and, for a run, the SHA-256 of the exact script and its outcome.
/// Best-effort — a journal that cannot be written never blocks or fails a run; the caller reports
/// a null path instead.
/// </summary>
public static class TrustJournal
{
    /// <summary>Override for tests; null = %LOCALAPPDATA%\TeklaMcp\trust-sessions.log.</summary>
    public static string? PathOverride { get; set; }

    public static string DefaultPath => PathOverride ?? System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeklaMcp", "trust-sessions.log");

    /// <summary>Appends one line; returns the file path, or null when it could not be written.</summary>
    public static string? Append(string sessionId, string evt, string details)
    {
        try
        {
            var path = DefaultPath;
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var line = DateTime.UtcNow.ToString("o") + "\t" + (sessionId ?? "-") + "\t" + evt + "\t" +
                       (details ?? "").Replace("\r", " ").Replace("\n", " ") + Environment.NewLine;
            File.AppendAllText(path, line);
            return path;
        }
        catch
        {
            return null;
        }
    }
}
