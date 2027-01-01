using DescagaCompronanteSRI.Persistence;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;

namespace DescagaCompronanteSRI.Jobs;

/// <summary>Finished: it ended. Waiting: SRI asked for a CAPTCHA. Busy: another process owns the account or the company turn.</summary>
public enum DirectOutcome { NotFound, AlreadyFinished, Finished, Waiting, Busy }

/// <summary>
/// Runs one accepted extraction in the current process, without Hangfire or the dispatcher. It keeps the same locks,
/// attempts and results, so the API shows it like any other and the normal worker can continue it if this process stops.
/// </summary>
public sealed class DirectExtraction(IDbContextFactory<CrawlerDbContext> factory, ExtractionWorker worker)
{
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    public async Task<DirectOutcome> RunAsync(Guid id, CancellationToken token)
    {
        while (true)
        {
            int attempts;
            await using (var db = await factory.CreateDbContextAsync(token))
            {
                var record = await db.Extractions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
                if (record is null) return DirectOutcome.NotFound;
                if (ExtractionLifecycle.IsTerminal(record.JobStatus)) return DirectOutcome.AlreadyFinished;
                if (record.NextRetryAt > DateTimeOffset.UtcNow) return DirectOutcome.Waiting;
                attempts = record.AttemptCount;
                // Taken out of the outbox; the recovery of lost deliveries still covers it if this process dies.
                await db.Dispatches.Where(x => x.ExtractionId == id).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.DispatchedAt, DateTimeOffset.UtcNow).SetProperty(x => x.HangfireJobId, "direct"), token);
            }
            await worker.ExecuteAsync(id, token);
            await using (var db = await factory.CreateDbContextAsync(token))
            {
                var record = await db.Extractions.AsNoTracking().SingleAsync(x => x.Id == id, token);
                if (ExtractionLifecycle.IsTerminal(record.JobStatus)) return DirectOutcome.Finished;
                if (record.NextRetryAt is not null) return DirectOutcome.Waiting;
                if (record.AttemptCount == attempts) return DirectOutcome.Busy;
            }
            await Task.Delay(RetryDelay, token);
        }
    }
}

/// <summary>Keeps direct executions independent from the queue: nothing is published or scheduled.</summary>
public sealed class NoQueueClient : IBackgroundJobClient
{
    public string Create(Job job, IState state) => "";
    public bool ChangeState(string jobId, IState state, string expectedState) => false;
}
