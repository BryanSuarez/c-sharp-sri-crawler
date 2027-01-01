using DescagaCompronanteSRI.Diagnostics;
using DescagaCompronanteSRI.Persistence;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DescagaCompronanteSRI.Jobs;

public sealed class JobDispatcher(IServiceScopeFactory scopes, IOptions<ExtractionJobOptions> options,
    ILogger<JobDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await DispatchOnceAsync(stoppingToken); }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            { ExtractionDiagnostics.Event(logger, LogLevel.Warning, DiagnosticEvent.DiagnosticsUnavailable, code: "dispatchUnavailable", errorType: e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(options.Value.DispatchIntervalSeconds), stoppingToken);
        }
    }
    public async Task DispatchOnceAsync(CancellationToken token)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CrawlerDbContext>();
        var jobs = scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>();
        await ReconcileCancellationsAsync(db, token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var dispatchLock = CompanyWorkload.LockKey("sri-fair-dispatcher");
        if (!await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({dispatchLock}) AS \"Value\"").SingleAsync(token)) return;
        var now = DateTimeOffset.UtcNow;
        var reserved = from dispatch in db.Dispatches
            join extraction in db.Extractions on dispatch.ExtractionId equals extraction.Id
            where extraction.JobStatus != JobStatus.Completed && extraction.JobStatus != JobStatus.Failed && extraction.JobStatus != JobStatus.Cancelled
                && (extraction.ExpiresAt > now || extraction.JobStatus == JobStatus.CancellationRequested)
                && (dispatch.DispatchedAt != null || extraction.JobStatus == JobStatus.Running || extraction.JobStatus == JobStatus.CancellationRequested)
            select extraction;
        var available = Math.Max(0, options.Value.MaxDispatchedExtractions - await reserved.CountAsync(token));
        var published = new List<(Guid Id, string Company)>();
        for (var slot = 0; slot < available; slot++)
        {
            // Oldest turn per company, then FIFO within that company. Leave the rest in the outbox.
            var next = await (from dispatch in db.Dispatches
                join extraction in db.Extractions on dispatch.ExtractionId equals extraction.Id
                where dispatch.DispatchedAt == null && (extraction.JobStatus == JobStatus.Queued ||
                        extraction.JobStatus == JobStatus.Retrying && extraction.NextRetryAt != null && extraction.NextRetryAt <= now)
                    && extraction.ExpiresAt > now && (extraction.EncryptedPassword != null || extraction.RetryMode == SelectedRetryMode.Parsing)
                    && reserved.Count(x => x.CompanyId == extraction.CompanyId) < options.Value.MaxConcurrentPerCompany
                let lastTurn = (from previous in db.Dispatches
                    join owner in db.Extractions on previous.ExtractionId equals owner.Id
                    where owner.CompanyId == extraction.CompanyId
                    select previous.DispatchedAt).Max()
                orderby lastTurn ?? DateTimeOffset.MinValue, extraction.CreatedAt, extraction.Id
                select new { Dispatch = dispatch, extraction.CompanyId }).FirstOrDefaultAsync(token);
            if (next is null) break;
            var item = next.Dispatch;
            item.HangfireJobId = jobs.Enqueue<ExtractionWorker>(x => x.ExecuteAsync(item.ExtractionId, CancellationToken.None));
            item.DispatchedAt = DateTimeOffset.UtcNow;
            // From here the usual recovery of queued retries applies again.
            await db.Extractions.Where(x => x.Id == item.ExtractionId && x.JobStatus == JobStatus.Retrying)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRetryAt, (DateTimeOffset?)null).SetProperty(x => x.LastActivityAt, now), token);
            await db.SaveChangesAsync(token);
            published.Add((item.ExtractionId, next.CompanyId));
        }
        db.ChangeTracker.Clear();
        var stale = await db.Extractions.Where(x => x.ExpiresAt > now && ((x.JobStatus == JobStatus.Running && x.LastActivityAt < now.AddMinutes(-2)) || (x.JobStatus == JobStatus.Queued && x.CreatedAt < now.AddMinutes(-2) && (x.LastActivityAt == null || x.LastActivityAt < now.AddMinutes(-2))
            && db.Dispatches.Any(d => d.ExtractionId == x.Id && d.DispatchedAt != null && d.DispatchedAt < now.AddMinutes(-2)))))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(20).ToListAsync(token);
        foreach (var job in stale)
        {
            using var logScope = ExtractionDiagnostics.SafeScope(logger, new Dictionary<string, object> { ["extractionId"] = job.Id, ["companyId"] = job.CompanyId });
            ExtractionDiagnostics.Event(logger, LogLevel.Warning, DiagnosticEvent.DispatchRecovered, code: "staleExecution");
            jobs.Enqueue<ExtractionWorker>(x => x.ExecuteAsync(job.Id, CancellationToken.None));
            // Active account locks still guard paused/live workers. Avoid dispatching on every poll.
            job.LastActivityAt = now;
        }
        var expired = await db.Extractions.Where(x => x.ExpiresAt <= now && (x.EncryptedPassword != null || (x.RetryMode == SelectedRetryMode.Parsing && (x.JobStatus == JobStatus.Queued || x.JobStatus == JobStatus.Retrying || x.JobStatus == JobStatus.Running)))).OrderBy(x => x.ExpiresAt).ThenBy(x => x.Id).Take(100).ToListAsync(token);
        foreach (var candidate in expired)
        {
            var job = (await ExtractionLifecycle.LockAsync(db, candidate.Id, token))!;
            if (job.JobStatus == JobStatus.CancellationRequested) continue;
            job.EncryptedPassword = null;
            if (ExtractionLifecycle.IsTerminal(job.JobStatus)) continue;
            var activeAttempt = job.ActiveAttemptId is Guid attemptId ? await db.Attempts.SingleOrDefaultAsync(x => x.Id == attemptId, token) : null;
            if (activeAttempt is not null && activeAttempt.FinishedAt is null) AttemptDiagnosticsStore.MarkInterrupted(activeAttempt, now);
            job.JobStatus = JobStatus.Failed;
            job.FailureCode = "credentialsExpired";
            job.NextRetryAt = null;
            job.ExtractionStatus = await db.Results.AnyAsync(x => x.ExtractionId == job.Id && x.DownloadStatus == Models.Enums.DocumentDownloadStatus.Downloaded, token)
                ? Models.Enums.ExtractionStatus.Partial : Models.Enums.ExtractionStatus.Failed;
            job.Stage = ExtractionStage.Finished;
            job.FinishedAt = now;
            var pagination = ExtractionJobs.Deserialize<Models.Responses.PaginationProgress>(job.PaginationJson);
            pagination.Status = Models.Enums.PaginationStatus.Incomplete;
            job.PaginationJson = ExtractionJobs.Serialize(pagination);
            db.Failures.Add(new() { ExtractionId = job.Id, AttemptId = job.ActiveAttemptId, CreatedAt = now,
                ErrorJson = ExtractionJobs.Serialize(new { code = "credentialsExpired", message = "Extraction credentials have expired." }) });
        }
        await db.SaveChangesAsync(token);
        // Retry queue publication failures without needing the API or Laravel to be running.
        var orphanedRetries = await db.Extractions.AsNoTracking().Where(x => x.JobStatus == JobStatus.Retrying && x.NextRetryAt == null && x.LastActivityAt < now.AddMinutes(-3)).OrderBy(x => x.LastActivityAt).ThenBy(x => x.Id).Take(20).ToListAsync(token);
        foreach (var job in orphanedRetries)
        {
            jobs.Enqueue<ExtractionWorker>(x => x.ExecuteAsync(job.Id, CancellationToken.None));
            await db.Extractions.Where(x => x.Id == job.Id && x.JobStatus == JobStatus.Retrying)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastActivityAt, now), token);
        }
        await transaction.CommitAsync(token);
        foreach (var item in published)
        {
            using var logScope = ExtractionDiagnostics.SafeScope(logger, new Dictionary<string, object> { ["extractionId"] = item.Id, ["companyId"] = item.Company });
            ExtractionDiagnostics.Event(logger, LogLevel.Information, DiagnosticEvent.Dispatched);
        }
    }
    private async Task ReconcileCancellationsAsync(CrawlerDbContext db, CancellationToken token)
    {
        var pending = await db.Extractions.AsNoTracking().Where(x => x.JobStatus == JobStatus.CancellationRequested)
            .OrderBy(x => x.CancellationRequestedAt).ThenBy(x => x.Id).Select(x => new { x.Id, x.TaxpayerId })
            .Take(100).ToListAsync(token);
        foreach (var item in pending)
        {
            var settings = new NpgsqlConnectionStringBuilder(options.Value.ConnectionString) { Pooling = false, CommandTimeout = 10 };
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            // A live worker keeps this lock until its browser session is closed.
            if (!await ExtractionLifecycle.TryLockTaxpayerAsync(connection, item.TaxpayerId, token)) continue;
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var record = (await ExtractionLifecycle.LockAsync(db, item.Id, token))!;
            if (record.JobStatus != JobStatus.CancellationRequested) continue;
            await ExtractionLifecycle.CancelAsync(db, record, DateTimeOffset.UtcNow, token);
            await transaction.CommitAsync(token);
            ExtractionDiagnostics.Safely(() => logger.LogInformation(new EventId(1422, "CancellationRecovered"),
                "Pending cancellation recovered for extraction {extractionId}, company {companyId}.", record.Id, record.CompanyId));
        }
        db.ChangeTracker.Clear();
    }

}
