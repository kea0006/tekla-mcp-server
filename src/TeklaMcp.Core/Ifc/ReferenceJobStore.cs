using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Ifc;

/// <summary>
/// Background jobs for reference-model insertion/placement (lot 4). A 719 MB IFC insert ran past
/// the client's ~55 s budget: the call was reported as failed although Tekla finished it. Here
/// the call returns a job id at once (or the result when it finished within the wait), and the
/// job keeps its outcome for <c>tekla_get_reference_model_job</c>. In memory: jobs end with the server.
/// </summary>
public sealed class ReferenceJobStore
{
    private readonly ConcurrentDictionary<string, ReferenceModelJob> _jobs =
        new ConcurrentDictionary<string, ReferenceModelJob>(StringComparer.OrdinalIgnoreCase);
    private int _counter;

    /// <summary>
    /// Runs <paramref name="work"/> on a background thread. The job starts as "not_written"; the
    /// work sets job.Outcome to "unknown" right before its first mutating call, and returns true
    /// once the change is in the model (then "committed"). An exception keeps the outcome the work
    /// had reached — "unknown" after the write began, never "not written".
    /// </summary>
    public ReferenceModelJob Start(ReferenceModelJob job, Func<ReferenceModelJob, bool> work, double waitSeconds)
    {
        job.JobId = "ref-" + DateTime.UtcNow.ToString("HHmmss", CultureInfo.InvariantCulture) + "-" +
                    Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture);
        job.State = "running";
        job.Applied = true;
        job.Outcome = WriteOutcome.NotWritten;
        job.StartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        _jobs[job.JobId] = job;
        var clock = Stopwatch.StartNew();
        var task = Task.Run(() =>
        {
            try
            {
                var done = work(job);
                lock (job)
                {
                    job.State = done ? "done" : "failed";
                    if (done) job.Outcome = WriteOutcome.Committed;
                }
            }
            catch (Exception ex)
            {
                lock (job)
                {
                    job.State = "failed";
                    job.Message = (job.Message == null ? "" : job.Message + " ") + ErrorText.Flatten(ex);
                }
            }
            finally
            {
                lock (job)
                {
                    job.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1);
                    job.FinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }
        });
        task.Wait(TimeSpan.FromSeconds(Math.Max(0, Math.Min(waitSeconds, 50))));
        return Snapshot(job, clock);
    }

    public ReferenceModelJob? Get(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !_jobs.TryGetValue(jobId!.Trim(), out var job)) return null;
        return Snapshot(job, null);
    }

    private static ReferenceModelJob Snapshot(ReferenceModelJob job, Stopwatch? clock)
    {
        lock (job)
        {
            if (job.State == "running" && clock != null) job.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1);
            return new ReferenceModelJob
            {
                JobId = job.JobId, Kind = job.Kind, State = job.State, Outcome = job.Outcome, Applied = job.Applied,
                StartedAt = job.StartedAt, FinishedAt = job.FinishedAt, ElapsedSeconds = job.ElapsedSeconds,
                Request = job.Request, Before = job.Before, After = job.After, Target = job.Target,
                Message = job.State == "running"
                    ? "Still running in Tekla — poll tekla_get_reference_model_job with this jobId. Do not start it again."
                    : job.Message,
                Warnings = new System.Collections.Generic.List<string>(job.Warnings),
                Backend = job.Backend,
            };
        }
    }
}
