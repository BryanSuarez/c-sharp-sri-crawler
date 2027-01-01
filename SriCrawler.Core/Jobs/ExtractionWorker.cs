using System.Runtime.CompilerServices;
using DescagaCompronanteSRI.Diagnostics;
using DescagaCompronanteSRI.Services;
using DescagaCompronanteSRI.Contracts;
using DescagaCompronanteSRI.Models.Dtos;
using DescagaCompronanteSRI.Models.Enums;
using DescagaCompronanteSRI.Models.Extraction;
using DescagaCompronanteSRI.Models.Responses;
using DescagaCompronanteSRI.Persistence;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DescagaCompronanteSRI.Jobs;

public sealed partial class ExtractionWorker(IDbContextFactory<CrawlerDbContext> factory, IReceivedExtractionRunner runner,
    CredentialCipher cipher, ISriDocumentJsonParser parser, IDocumentStorage storage,
    IBackgroundJobClient jobs, IOptions<ExtractionJobOptions> options, ILogger<ExtractionWorker> logger, IDocumentValidator validator, IOptions<DescagaCompronanteSRI.Validation.DocumentValidationOptions> validationOptions, IDocumentReuseResolver? reuseResolver = null, TimeProvider? clock = null)
{
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(Guid extractionId, CancellationToken cancellationToken)
    {
        using var logScope = ExtractionDiagnostics.SafeScope(logger, new Dictionary<string, object> { ["extractionId"] = extractionId });
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var record = await db.Extractions.SingleOrDefaultAsync(x => x.Id == extractionId, cancellationToken);
        if (record is null || ExtractionLifecycle.IsTerminal(record.JobStatus)) return;
        using var companyScope = ExtractionDiagnostics.SafeScope(logger, new Dictionary<string, object> { ["companyId"] = record.CompanyId });
        var connectionOptions = new NpgsqlConnectionStringBuilder(options.Value.ConnectionString) { Pooling = false, KeepAlive = 10, CommandTimeout = 10 };
        await using var connection = new NpgsqlConnection(connectionOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        if (!await ExtractionLifecycle.TryLockTaxpayerAsync(connection, record.TaxpayerId, cancellationToken))
        {
            ExtractionDiagnostics.Event(logger, LogLevel.Information, DiagnosticEvent.TaxpayerBusy, code: "taxpayerBusy");
            if (record.JobStatus is JobStatus.Queued or JobStatus.Retrying)
                jobs.Schedule<ExtractionWorker>(x => x.ExecuteAsync(extractionId, CancellationToken.None), TimeSpan.FromSeconds(30));
            return;
        }
        // Refresh after acquiring the account lock: a previous delivery may already have finished.
        await db.Entry(record).ReloadAsync(cancellationToken);
        if (ExtractionLifecycle.IsTerminal(record.JobStatus)) return;
        if (record.JobStatus == JobStatus.CancellationRequested)
        {
            await AcknowledgeCancellationAsync(extractionId, null);
            return;
        }
        if (!await CompanyWorkload.TryAcquireExecutionSlotAsync(connection, record.CompanyId, options.Value.MaxConcurrentPerCompany, cancellationToken))
        {
            ExtractionDiagnostics.Safely(() => logger.LogInformation(new EventId(1411, "CompanyExecutionDeferred"), "Company execution slots are occupied; the extraction remains pending."));
            if (record.JobStatus is JobStatus.Queued or JobStatus.Retrying)
                jobs.Schedule<ExtractionWorker>(x => x.ExecuteAsync(extractionId, CancellationToken.None), TimeSpan.FromSeconds(30));
            return;
        }
        await using var startTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        record = (await ExtractionLifecycle.LockAsync(db, extractionId, cancellationToken))!;
        if (ExtractionLifecycle.IsTerminal(record.JobStatus)) return;
        // A late delivery must not shorten a wait requested after a CAPTCHA.
        if (record.NextRetryAt > DateTimeOffset.UtcNow) return;
        if (record.JobStatus == JobStatus.CancellationRequested)
        {
            await ExtractionLifecycle.CancelAsync(db, record, DateTimeOffset.UtcNow, cancellationToken);
            await startTransaction.CommitAsync(cancellationToken);
            return;
        }
        var deferrals = await db.Attempts.Where(x => x.ExtractionId == extractionId && x.ErrorCode == ExtractionFailures.Captcha)
            .Select(x => x.Number).ToListAsync(cancellationToken);
        // Every wait starts a new set of short retries.
        var lastDeferral = deferrals.DefaultIfEmpty(0).Max();
        var transientFailures = await db.Attempts.CountAsync(x => x.ExtractionId == extractionId && x.Number > lastDeferral &&
            ExtractionFailures.Transient.Contains(x.ErrorCode), cancellationToken);
        if (record.ExpiresAt <= DateTimeOffset.UtcNow || (record.EncryptedPassword is null && record.RetryMode != SelectedRetryMode.Parsing) || transientFailures >= 3)
        {
            await FailAsync(db, record, "executionExpired", cancellationToken);
            await startTransaction.CommitAsync(cancellationToken);
            return;
        }
        var query = ExtractionJobs.Deserialize<ReceivedDocumentsQuery>(record.QueryJson) with { Password = record.EncryptedPassword is null ? "" : cipher.Decrypt(record.EncryptedPassword, record.Id), DownloadPolicy = record.DownloadPolicy };
        var selectedIds = record.RetrySelectionJson is null ? Array.Empty<long>() : ExtractionJobs.Deserialize<long[]>(record.RetrySelectionJson);
        if (record.RetryMode == SelectedRetryMode.Download)
            query = query with { SelectedAccessKeys = (await db.Results.AsNoTracking().Where(x => x.ExtractionId == record.SourceExtractionId && selectedIds.Contains(x.Id))
                .Select(x => x.Identity).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal) };
        using var queryScope = ExtractionDiagnostics.SafeScope(logger, new Dictionary<string, object> {
            ["year"] = query.Year, ["month"] = query.Month,
            ["documentType"] = ExtractionDiagnostics.Name(query.DocumentType), ["format"] = ExtractionDiagnostics.Name(query.DownloadFormat) });
        var unfinished = await db.Attempts.Where(x => x.ExtractionId == extractionId && x.FinishedAt == null).ToListAsync(cancellationToken);
        foreach (var previous in unfinished) AttemptDiagnosticsStore.MarkInterrupted(previous, DateTimeOffset.UtcNow);
        var attemptId = Guid.NewGuid();
        record.AttemptCount++;
        record.ActiveAttemptId = attemptId;
        record.JobStatus = JobStatus.Running;
        record.FailureCode = null;
        record.NextRetryAt = null;
        record.Stage = record.RetryMode == SelectedRetryMode.Parsing ? ExtractionStage.Processing : ExtractionStage.Login;
        record.StartedAt ??= DateTimeOffset.UtcNow;
        record.LastActivityAt = DateTimeOffset.UtcNow;
        record.PaginationJson = ExtractionJobs.Serialize(new PaginationProgress());
        db.Attempts.Add(new() { Id = attemptId, ExtractionId = extractionId, Number = record.AttemptCount, StartedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(cancellationToken);
        await startTransaction.CommitAsync(cancellationToken);
        await startTransaction.DisposeAsync();
        var diagnostics = new ExtractionDiagnostics(clock ?? TimeProvider.System, logger);
        using var diagnosticsScope = diagnostics.Enter(extractionId, record.CompanyId, attemptId, record.AttemptCount);
        await AttemptDiagnosticsStore.SaveAsync(db, extractionId, attemptId, diagnostics.Snapshot(), cancellationToken);
        ExtractionDiagnostics.Event(logger, LogLevel.Information, DiagnosticEvent.AttemptStarted, stage: record.Stage);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var deadline = DateTimeOffset.UtcNow.AddHours(options.Value.AttemptTimeoutHours);
        execution.CancelAfter(TimeSpan.FromHours(options.Value.AttemptTimeoutHours));
        var progress = new PersistentExtractionProgress(factory, parser, storage, extractionId, attemptId, query, validator, validationOptions, reuseResolver);
        var stalled = new StrongBox<bool>();
        var cancellationMonitor = MonitorAsync(extractionId, attemptId, progress, stalled, execution);
        var heartbeat = HeartbeatAsync(connection, extractionId, attemptId, execution);
        try
        {
            var response = record.RetryMode == SelectedRetryMode.Parsing
                ? await RunParsingRetryAsync(record, selectedIds, progress, execution.Token)
                : await runner.RunAsync(query, progress, execution.Token);
            if (record.RetryMode == SelectedRetryMode.Download && response.QuerySucceeded)
                await RecordUnseenSelectionsAsync(record, selectedIds, progress, response, execution.Token);
            if (await progress.HasUnseenDocumentsAsync(execution.Token))
            {
                response.Pagination.Status = PaginationStatus.Incomplete;
                response.Errors.Add(new(ExtractionErrorCode.PaginationInconsistent, "Documents from an earlier attempt could not be verified."));
            }
            await progress.CheckpointAsync(response, execution.Token);
            if (response.Interruption == ExtractionErrorCode.CaptchaRejected && deferrals.Count < SriRetryPolicy.CaptchaDeferrals.Count)
            {
                diagnostics.Finish(DiagnosticsCoverage.Complete, DiagnosticOutcome.Failed);
                if (await DeferAsync(extractionId, attemptId, SriRetryPolicy.CaptchaDeferrals[deferrals.Count], execution.Token)) return;
            }
            diagnostics.Finish(DiagnosticsCoverage.Complete, response.Status is ExtractionStatus.Completed or ExtractionStatus.NoDocuments ? DiagnosticOutcome.Succeeded : DiagnosticOutcome.Failed);
            if (!await CompleteAsync(extractionId, attemptId, JobStatus.Completed, null, execution.Token, record.RetryMode == SelectedRetryMode.Parsing && response.Status != ExtractionStatus.Completed, response.FailureCode)) return;
            ExtractionDiagnostics.Event(logger, LogLevel.Information, DiagnosticEvent.AttemptFinished, durationMs: diagnostics.Snapshot().ActiveDurationMs,
                outcome: response.Status is ExtractionStatus.Completed or ExtractionStatus.NoDocuments ? DiagnosticOutcome.Succeeded : DiagnosticOutcome.Failed, detail: ExtractionDiagnostics.Name(response.Status));
        }
        catch (Exception e)
        {
            diagnostics.Finish(DiagnosticsCoverage.Incomplete, e is OperationCanceledException ? DiagnosticOutcome.Cancelled : DiagnosticOutcome.Failed);
            // The runner has unwound and disposed its session before cancellation is acknowledged.
            if (await AcknowledgeCancellationAsync(extractionId, attemptId)) return;
            if (e is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                ExtractionDiagnostics.Event(logger, LogLevel.Warning, DiagnosticEvent.AttemptInterrupted, code: "shutdown");
                await SetRetryingBestEffortAsync(extractionId, attemptId, "shutdown");
                throw;
            }
            ExtractionDiagnostics.Event(logger, LogLevel.Warning, DiagnosticEvent.AttemptInterrupted,
                code: execution.IsCancellationRequested ? "executionInterrupted" : "executionFailed", errorType: e.GetType().Name);
            var reason = stalled.Value ? ExtractionFailures.Stalled : ExtractionFailures.Classify(e);
            // Never turn an exhausted execution into a successful Hangfire/business result.
            if (transientFailures < 2 && record.ExpiresAt > DateTimeOffset.UtcNow && DateTimeOffset.UtcNow < deadline)
            {
                if (await SetRetryingBestEffortAsync(extractionId, attemptId, reason))
                {
                    jobs.Schedule<ExtractionWorker>(x => x.ExecuteAsync(extractionId, CancellationToken.None),
                        TimeSpan.FromSeconds(transientFailures == 0 ? 30 : 120));
                    ExtractionDiagnostics.Event(logger, LogLevel.Warning, DiagnosticEvent.RetryScheduled,
                        code: reason, detail: transientFailures == 0 ? 30 : 120);
                }
            }
            else
            {
                if (await CompleteAsync(extractionId, attemptId, JobStatus.Failed,
                    reason != ExtractionFailures.Interrupted ? reason : execution.IsCancellationRequested ? "executionInterrupted" : "executionFailed", CancellationToken.None))
                    ExtractionDiagnostics.Event(logger, LogLevel.Error, DiagnosticEvent.AttemptFinished, code: "executionFailed");
            }
        }
        finally
        {
            execution.Cancel();
            try { await Task.WhenAll(heartbeat, cancellationMonitor); } catch (OperationCanceledException) { }
        }
    }
    private async Task HeartbeatAsync(NpgsqlConnection connection, Guid id, Guid attempt, CancellationTokenSource execution)
    {
        try
        {
            while (!execution.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), execution.Token);
                await using var probe = new NpgsqlCommand("SELECT 1", connection);
                await probe.ExecuteScalarAsync(execution.Token);
                await using var db = await factory.CreateDbContextAsync(execution.Token);
                if (ExtractionDiagnostics.Current is { } diagnostics)
                    await AttemptDiagnosticsStore.SaveAsync(db, id, attempt, diagnostics.Snapshot(), execution.Token);
                var updated = await db.Extractions.Where(x => x.Id == id && x.ActiveAttemptId == attempt && x.JobStatus == JobStatus.Running && x.ExpiresAt > DateTimeOffset.UtcNow)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastActivityAt, DateTimeOffset.UtcNow), execution.Token);
                if (updated == 0) { execution.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested) { }
        catch (Exception) { execution.Cancel(); }
    }
    private async Task<bool> SetRetryingBestEffortAsync(Guid id, Guid attempt, string code)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var record = (await ExtractionLifecycle.LockAsync(db, id, CancellationToken.None))!;
            if (record.ActiveAttemptId != attempt || ExtractionLifecycle.IsTerminal(record.JobStatus)) return false;
            if (record.JobStatus == JobStatus.CancellationRequested)
            {
                await ExtractionLifecycle.CancelAsync(db, record, DateTimeOffset.UtcNow, CancellationToken.None);
                await transaction.CommitAsync();
                return false;
            }
            if (ExtractionDiagnostics.Current is { } diagnostics)
                await AttemptDiagnosticsStore.SaveAsync(db, id, attempt, diagnostics.Snapshot(), CancellationToken.None);
            record.JobStatus = JobStatus.Retrying;
            record.FailureCode = code;
            record.LastActivityAt = DateTimeOffset.UtcNow;
            await db.Attempts.Where(x => x.Id == attempt).ExecuteUpdateAsync(s => s.SetProperty(x => x.FinishedAt, DateTimeOffset.UtcNow).SetProperty(x => x.ErrorCode, code));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return true;
        }
        catch (Exception) { return false; /* The reconciler recovers stale executions when persistence returns. */ }
    }

    /// <summary>Returns the extraction to the outbox until the wait ends, so it does not hold anyone else's turn.</summary>
    private async Task<bool> DeferAsync(Guid id, Guid attempt, TimeSpan wait, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var record = (await ExtractionLifecycle.LockAsync(db, id, token))!;
        var now = DateTimeOffset.UtcNow;
        if (record.ActiveAttemptId != attempt || record.JobStatus != JobStatus.Running || now + wait >= record.ExpiresAt) return false;
        if (ExtractionDiagnostics.Current is { } diagnostics)
            await AttemptDiagnosticsStore.SaveAsync(db, id, attempt, diagnostics.Snapshot(), token);
        record.JobStatus = JobStatus.Retrying;
        record.Stage = ExtractionStage.Queued;
        record.FailureCode = ExtractionFailures.Captcha;
        record.NextRetryAt = ExtractionLifecycle.Timestamp(now + wait);
        record.LastActivityAt = now;
        await db.Attempts.Where(x => x.Id == attempt).ExecuteUpdateAsync(s => s.SetProperty(x => x.FinishedAt, now)
            .SetProperty(x => x.ErrorCode, ExtractionFailures.Captcha), token);
        await db.Dispatches.Where(x => x.ExtractionId == id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.DispatchedAt, (DateTimeOffset?)null).SetProperty(x => x.HangfireJobId, (string?)null), token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        ExtractionDiagnostics.Event(logger, LogLevel.Warning, DiagnosticEvent.ExtractionDeferred, code: ExtractionFailures.Captcha, detail: (int)wait.TotalSeconds);
        return true;
    }

    private async Task MonitorAsync(Guid id, Guid attempt, PersistentExtractionProgress progress, StrongBox<bool> stalled, CancellationTokenSource execution)
    {
        try
        {
            while (!execution.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(options.Value.CancellationPollIntervalSeconds), execution.Token);
                if (progress.Idle > TimeSpan.FromSeconds(options.Value.StallTimeoutSeconds)) { stalled.Value = true; execution.Cancel(); return; }
                await using var db = await factory.CreateDbContextAsync(execution.Token);
                if (!await db.Extractions.AnyAsync(x => x.Id == id && x.ActiveAttemptId == attempt && x.JobStatus == JobStatus.Running, execution.Token))
                { execution.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested) { }
        catch (Exception) { execution.Cancel(); }
    }

    private async Task<bool> AcknowledgeCancellationAsync(Guid id, Guid? attempt)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var record = (await ExtractionLifecycle.LockAsync(db, id, CancellationToken.None))!;
        if (record.JobStatus == JobStatus.Cancelled) return true;
        if (record.JobStatus != JobStatus.CancellationRequested || (attempt is not null && record.ActiveAttemptId != attempt)) return false;
        await ExtractionLifecycle.CancelAsync(db, record, DateTimeOffset.UtcNow, CancellationToken.None);
        await transaction.CommitAsync();
        ExtractionDiagnostics.Safely(() => logger.LogInformation(new EventId(1421, "ExtractionCancelled"),
            "Extraction {extractionId} cancelled after session cleanup; confirmed documents were preserved.", id));
        return true;
    }
    private static async Task FailAsync(CrawlerDbContext db, ExtractionRecord record, string code, CancellationToken token)
    {
        record.JobStatus = JobStatus.Failed;
        record.FailureCode = code;
        record.NextRetryAt = null;
        record.EncryptedPassword = null;
        record.FinishedAt = DateTimeOffset.UtcNow;
        record.Stage = ExtractionStage.Finished;
        var pagination = ExtractionJobs.Deserialize<PaginationProgress>(record.PaginationJson);
        pagination.Status = PaginationStatus.Incomplete;
        record.PaginationJson = ExtractionJobs.Serialize(pagination);
        record.ExtractionStatus = await db.Results.AnyAsync(x => x.ExtractionId == record.Id &&
            x.DownloadStatus == DocumentDownloadStatus.Downloaded, token) ? ExtractionStatus.Partial : ExtractionStatus.Failed;
        db.Failures.Add(new() { ExtractionId = record.Id, AttemptId = record.ActiveAttemptId, CreatedAt = DateTimeOffset.UtcNow,
            ErrorJson = ExtractionJobs.Serialize(new { code, message = "The extraction can no longer execute." }) });
        await db.SaveChangesAsync(token);
    }
    private async Task<bool> CompleteAsync(Guid id, Guid attempt, JobStatus status, string? errorCode, CancellationToken token, bool retryParsingFailed = false, string? failureCode = null)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var e = (await ExtractionLifecycle.LockAsync(db, id, token))!;
        if (e.ActiveAttemptId != attempt || ExtractionLifecycle.IsTerminal(e.JobStatus)) return false;
        if (e.JobStatus == JobStatus.CancellationRequested)
        {
            await ExtractionLifecycle.CancelAsync(db, e, DateTimeOffset.UtcNow, token);
            await transaction.CommitAsync(token);
            ExtractionDiagnostics.Safely(() => logger.LogInformation(new EventId(1421, "ExtractionCancelled"),
                "Extraction {extractionId} cancelled after session cleanup; confirmed documents were preserved.", id));
            return false;
        }
        if (ExtractionDiagnostics.Current is { } diagnostics)
            await AttemptDiagnosticsStore.SaveAsync(db, id, attempt, diagnostics.Snapshot(), token);
        var rows = db.Results.Where(x => x.ExtractionId == id && (x.DocumentId != null || x.SeenAttemptId == attempt));
        var total = await rows.CountAsync(token);
        var saved = await rows.CountAsync(x => x.DownloadStatus == DocumentDownloadStatus.Downloaded, token);
        var pagination = ExtractionJobs.Deserialize<PaginationProgress>(e.PaginationJson);
        if (status == JobStatus.Failed) pagination.Status = PaginationStatus.Incomplete;
        var complete = status == JobStatus.Completed && (e.RetryMode == SelectedRetryMode.Parsing || pagination.Status == PaginationStatus.Completed);
        var parsingFailures = e.RetryMode == SelectedRetryMode.Parsing ? await rows.CountAsync(x => x.JsonStatus != DocumentParseStatus.Parsed, token) : 0;
        e.ExtractionStatus = saved > 0 ? complete && total == saved && parsingFailures == 0 && !retryParsingFailed ? ExtractionStatus.Completed : ExtractionStatus.Partial
            : complete && total == 0 ? ExtractionStatus.NoDocuments : ExtractionStatus.Failed;
        e.PaginationJson = ExtractionJobs.Serialize(pagination);
        e.JobStatus = status;
        e.Stage = ExtractionStage.Finished;
        e.FinishedAt = DateTimeOffset.UtcNow;
        e.EncryptedPassword = null;
        e.FailureCode = e.ExtractionStatus is ExtractionStatus.Completed or ExtractionStatus.NoDocuments ? null : errorCode ?? failureCode;
        var run = await db.Attempts.SingleAsync(x => x.Id == attempt, token);
        run.FinishedAt = DateTimeOffset.UtcNow;
        run.ErrorCode = errorCode;
        if (errorCode is not null) db.Failures.Add(new() { ExtractionId = id, AttemptId = attempt, CreatedAt = DateTimeOffset.UtcNow,
            ErrorJson = ExtractionJobs.Serialize(new { code = errorCode, message = "Extraction interrupted; stored documents were preserved." }) });
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }
}
