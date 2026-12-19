using System;
using System.IO;
using TeklaMcp.Core.Models;
using TeklaMcp.Scripting;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>Trust session for one-call mutating scripts (fork lot 1).</summary>
public class TrustSessionTests
{
    private static WriteTarget Target(string path = @"C:\TeklaModels\91266", int? pid = 4242,
        string? started = "2026-12-19 08:00:00") =>
        new WriteTarget { ModelName = "91266", ModelPath = path, TeklaPid = pid, TeklaStartedAt = started };

    private sealed class Clock
    {
        public DateTime Now = new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc);
    }

    private static (TrustSessionStore store, Clock clock, string token) Opened(TimeSpan? duration = null)
    {
        var clock = new Clock();
        var store = new TrustSessionStore(() => clock.Now);
        var info = store.Open(Target(), duration, out var token, out var error);
        Assert.NotNull(info);
        Assert.Null(error);
        return (store, clock, token!);
    }

    [Fact]
    public void A_valid_token_is_accepted_on_the_same_model_and_process()
    {
        var (store, clock, token) = Opened();
        Assert.StartsWith("trust-", token);
        clock.Now = clock.Now.AddMinutes(30);
        var s = store.Validate(token, Target(@"c:\teklamodels\91266\"), out var error);
        Assert.Null(error);
        Assert.NotNull(s);
        Assert.Equal(1, s!.Runs);
        Assert.Equal(90, s.MinutesLeft);
        Assert.Equal(120, s.DurationMinutes);
    }

    [Fact]
    public void An_expired_session_is_refused_and_stays_ended()
    {
        var (store, clock, token) = Opened();
        clock.Now = clock.Now.AddHours(2).AddSeconds(1);
        Assert.Null(store.Validate(token, Target(), out var error));
        Assert.Contains("expired", error);
        clock.Now = clock.Now.AddHours(-1);
        Assert.Null(store.Validate(token, Target(), out error));
        Assert.Contains("Unknown trust session", error);
    }

    [Fact]
    public void A_session_is_valid_until_its_last_second_and_refused_at_its_end()
    {
        var (store, clock, token) = Opened(TimeSpan.FromMinutes(30));
        clock.Now = clock.Now.AddMinutes(30).AddSeconds(-1);
        Assert.NotNull(store.Validate(token, Target(), out _));
        clock.Now = clock.Now.AddSeconds(1);
        Assert.Null(store.Validate(token, Target(), out var error));
        Assert.Contains("expired", error);
    }

    [Fact]
    public void After_a_restart_the_old_token_stays_refused_even_on_the_original_process_values()
    {
        var (store, _, token) = Opened();
        Assert.Null(store.Validate(token, Target(pid: 9999, started: "2026-12-19 11:00:00"), out _));
        Assert.Null(store.Validate(token, Target(), out var error));
        Assert.Contains("Unknown trust session", error);
    }

    [Fact]
    public void Another_model_ends_the_session()
    {
        var (store, _, token) = Opened();
        Assert.Null(store.Validate(token, Target(@"C:\TeklaModels\COPIE-91266"), out var error));
        Assert.Contains("COPIE-91266", error);
        Assert.Null(store.Validate(token, Target(), out _));
    }

    [Theory]
    [InlineData(5555, "2026-12-19 08:00:00")]   // another process
    [InlineData(4242, "2026-12-19 10:15:00")]   // same PID reused after a restart
    [InlineData(null, null)]                    // process no longer identified
    public void A_Tekla_restart_ends_the_session(int? pid, string? started)
    {
        var (store, _, token) = Opened();
        Assert.Null(store.Validate(token, Target(pid: pid, started: started), out var error));
        Assert.Contains("restarted", error);
    }

    [Fact]
    public void A_wrong_token_is_refused_without_ending_the_session()
    {
        var (store, _, token) = Opened();
        Assert.Null(store.Validate("trust-0000", Target(), out var error));
        Assert.Contains("Unknown trust session", error);
        Assert.NotNull(store.Validate(token, Target(), out _));
    }

    [Fact]
    public void Without_an_identified_Tekla_process_no_session_opens()
    {
        var store = new TrustSessionStore();
        Assert.Null(store.Open(Target(pid: null), null, out var token, out var error));
        Assert.Null(token);
        Assert.Contains("could not be identified", error);
        Assert.Null(store.Open(Target(path: ""), null, out _, out error));
        Assert.Contains("No model is open", error);
    }

    [Fact]
    public void Duration_is_clamped_and_a_new_session_replaces_the_old_one()
    {
        var clock = new Clock();
        var store = new TrustSessionStore(() => clock.Now);
        var first = store.Open(Target(), TimeSpan.FromHours(48), out var t1, out _);
        Assert.Equal(480, first!.DurationMinutes);
        var second = store.Open(Target(), TimeSpan.FromMinutes(1), out var t2, out _);
        Assert.Equal(5, second!.DurationMinutes);
        Assert.Equal(first.SessionId, second.Replaced);
        Assert.NotEqual(t1, t2);
        Assert.Null(store.Validate(t1, Target(), out _));
        Assert.NotNull(store.Validate(t2, Target(), out _));
    }

    [Fact]
    public void Close_ends_the_session_and_checks_a_given_token()
    {
        var (store, _, token) = Opened();
        Assert.Null(store.Close("trust-wrong", out var error));
        Assert.Contains("does not name", error);
        Assert.NotNull(store.Active());
        Assert.NotNull(store.Close(token, out _));
        Assert.Null(store.Active());
        Assert.Null(store.Validate(token, Target(), out _));
        Assert.Null(store.Close(null, out error));
        Assert.Contains("No trust session", error);
    }

    [Fact]
    public void The_public_info_never_carries_the_token()
    {
        var (store, _, token) = Opened();
        var json = System.Text.Json.JsonSerializer.Serialize(store.Active());
        Assert.DoesNotContain(token, json);
    }

    [Fact]
    public void The_journal_appends_lines_and_never_throws()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tekla-trust-" + Guid.NewGuid().ToString("N"));
        var old = TrustJournal.PathOverride;
        try
        {
            TrustJournal.PathOverride = Path.Combine(dir, "trust-sessions.log");
            Assert.NotNull(TrustJournal.Append("ts-1", "open", "model=x"));
            Assert.NotNull(TrustJournal.Append("ts-1", "run", "sha256=abc\nsecond line"));
            var lines = File.ReadAllLines(TrustJournal.PathOverride);
            Assert.Equal(2, lines.Length);
            Assert.Contains("\trun\tsha256=abc second line", lines[1]);

            TrustJournal.PathOverride = Path.Combine(dir, "trust-sessions.log", "\0bad");
            Assert.Null(TrustJournal.Append("ts-1", "run", "x"));
        }
        finally
        {
            TrustJournal.PathOverride = old;
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
