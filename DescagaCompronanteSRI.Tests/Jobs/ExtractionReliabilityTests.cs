using DescagaCompronanteSRI.Jobs;
using DescagaCompronanteSRI.Models.Dtos;
using DescagaCompronanteSRI.Models.Enums;
using DescagaCompronanteSRI.Models.Responses;
using DescagaCompronanteSRI.Persistence;
using DescagaCompronanteSRI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Fixture = DescagaCompronanteSRI.Tests.Jobs.CompanyWorkloadTests.Fixture;

namespace DescagaCompronanteSRI.Tests.Jobs;

[Collection("HangfireHost")]
public sealed class ExtractionReliabilityTests
{
    private static ReceivedDocumentsQuery Query(string company = "reliable-a", string user = "1790012345001") => new()
    { CompanyId = company, User = user, Password = "reliability-fixture-only", Year = 2026, Month = 5,
        DocumentType = DocumentType.Invoice, DownloadFormat = DownloadFormat.Pdf };
    private static async Task<ExtractionSummary> Status(Fixture f, ExtractionAccepted job)
    {
        await using var db = f.Db();
        return (await new ExtractionJobs(db, f.Services.GetRequiredService<CredentialCipher>(), Options.Create(f.Options)).GetAsync(job.ExtractionId, job.CompanyId, default))!;
    }
    private static async Task EndWait(Fixture f, Guid id)
    { await using var db = f.Db(); await db.Extractions.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRetryAt, DateTimeOffset.UtcNow.AddSeconds(-1))); }

    [PostgresFact]
    public async Task Captcha_WaitsOutsideTheQueueAndLetsOtherAccountsRun()
    {
        await using var f = await Fixture.CreateAsync();
        var waiting = await f.Accept(Query()); await f.Dispatch();
        Assert.Equal([waiting.ExtractionId], f.Queue.Ids);
        var captcha = new ScriptedRunner(ScriptedRunner.Captcha);
        await f.Worker(captcha).ExecuteAsync(waiting.ExtractionId, default);

        var status = await Status(f, waiting);
        Assert.Equal(JobStatus.Retrying, status.JobStatus); Assert.Equal("captchaRejected", status.FailureCode);
        Assert.Contains("CAPTCHA", status.FailureMessage);
        Assert.InRange(status.NextRetryAt!.Value, DateTimeOffset.UtcNow.AddMinutes(4), DateTimeOffset.UtcNow.AddMinutes(6));
        await using (var db = f.Db())
        {
            Assert.NotNull((await db.Extractions.SingleAsync()).EncryptedPassword);
            Assert.Equal("captchaRejected", (await db.Attempts.SingleAsync()).ErrorCode);
            // Old enough for the recovery of lost retries, which must ignore deliberate waits.
            await db.Extractions.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastActivityAt, DateTimeOffset.UtcNow.AddMinutes(-4)));
        }
        var other = await f.Accept(Query("reliable-b", "1790099999001"));
        await f.Dispatch();
        Assert.Equal([waiting.ExtractionId, other.ExtractionId], f.Queue.Ids);
        await f.Worker(captcha).ExecuteAsync(waiting.ExtractionId, default);
        Assert.Equal(1, captcha.Calls);

        await f.Finish(other.ExtractionId); await EndWait(f, waiting.ExtractionId); await f.Dispatch();
        Assert.Equal([waiting.ExtractionId, other.ExtractionId, waiting.ExtractionId], f.Queue.Ids);
        Assert.Null((await Status(f, waiting)).NextRetryAt);
        await f.Worker(new ScriptedRunner(ScriptedRunner.Success)).ExecuteAsync(waiting.ExtractionId, default);
        status = await Status(f, waiting);
        Assert.Equal(JobStatus.Completed, status.JobStatus); Assert.Equal(ExtractionStatus.NoDocuments, status.ExtractionStatus);
        Assert.Null(status.FailureCode); Assert.Null(status.FailureMessage); Assert.Equal(2, status.Attempts);
    }

    [PostgresFact]
    public async Task Captcha_FailsWithItsReasonAfterTheLastWait()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query());
        var runner = new ScriptedRunner(ScriptedRunner.Captcha);
        foreach (var wait in SriRetryPolicy.CaptchaDeferrals)
        {
            await f.Worker(runner).ExecuteAsync(job.ExtractionId, default);
            var next = (await Status(f, job)).NextRetryAt!.Value - DateTimeOffset.UtcNow;
            Assert.InRange(next, wait - TimeSpan.FromMinutes(1), wait);
            await EndWait(f, job.ExtractionId);
        }
        await f.Worker(runner).ExecuteAsync(job.ExtractionId, default);
        var status = await Status(f, job);
        Assert.Equal(4, runner.Calls); Assert.Equal(JobStatus.Completed, status.JobStatus);
        Assert.Equal(ExtractionStatus.Failed, status.ExtractionStatus); Assert.Equal("captchaRejected", status.FailureCode); Assert.Null(status.NextRetryAt);
        await using var db = f.Db(); Assert.Null((await db.Extractions.SingleAsync()).EncryptedPassword);
    }

    [PostgresFact]
    public async Task Captcha_DoesNotWaitLongerThanTheCredentialsAreKept()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query());
        await using (var db = f.Db()) await db.Extractions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(3)));
        await f.Worker(new ScriptedRunner(ScriptedRunner.Captcha)).ExecuteAsync(job.ExtractionId, default);
        var status = await Status(f, job);
        Assert.Equal(ExtractionStatus.Failed, status.ExtractionStatus); Assert.Equal("captchaRejected", status.FailureCode);
    }

    [PostgresFact]
    public async Task WaitingExtraction_CanBeCancelled()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query());
        await f.Worker(new ScriptedRunner(ScriptedRunner.Captcha)).ExecuteAsync(job.ExtractionId, default);
        await using (var db = f.Db())
            await new ExtractionJobs(db, f.Services.GetRequiredService<CredentialCipher>(), Options.Create(f.Options)).CancelAsync(job.ExtractionId, job.CompanyId, null, default);
        var status = await Status(f, job);
        Assert.Equal(JobStatus.Cancelled, status.JobStatus); Assert.Null(status.NextRetryAt);
        await EndWait(f, job.ExtractionId); await f.Dispatch(); Assert.Empty(f.Queue.Ids);
    }

    [PostgresFact]
    public async Task StalledExtraction_IsReleasedAndRetried()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query());
        f.Options.StallTimeoutSeconds = 1; f.Options.CancellationPollIntervalSeconds = 1;
        await f.Worker(new ScriptedRunner(ScriptedRunner.Hang)).ExecuteAsync(job.ExtractionId, default).WaitAsync(TimeSpan.FromSeconds(20));
        var status = await Status(f, job);
        Assert.Equal(JobStatus.Retrying, status.JobStatus); Assert.Equal("extractionStalled", status.FailureCode); Assert.Null(status.NextRetryAt);
        await using var db = f.Db(); Assert.Equal("extractionStalled", (await db.Attempts.SingleAsync()).ErrorCode);
    }

    [PostgresFact]
    public async Task UnavailablePortal_IsRetriedShortlyAndThenExplained()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query());
        var runner = new ScriptedRunner(ScriptedRunner.PortalDown);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await f.Worker(runner).ExecuteAsync(job.ExtractionId, default);
            Assert.Equal("portalUnavailable", (await Status(f, job)).FailureCode);
        }
        var status = await Status(f, job);
        Assert.Equal(3, runner.Calls); Assert.Equal(JobStatus.Failed, status.JobStatus); Assert.Contains("did not answer", status.FailureMessage);
    }

    private static DirectExtraction Direct(Fixture f, IReceivedExtractionRunner runner) => new(
        f.Services.GetRequiredService<IDbContextFactory<CrawlerDbContext>>(), f.Worker(runner)) { RetryDelay = TimeSpan.FromMilliseconds(20) };

    [PostgresFact]
    public async Task DirectExecution_FinishesWithoutTheQueueAndIsNotPublishedLater()
    {
        await using var f = await Fixture.CreateAsync(); f.Queue.Fail = true;
        var job = await f.Accept(Query()); var runner = new ScriptedRunner(ScriptedRunner.Success);
        Assert.Equal(DirectOutcome.Finished, await Direct(f, runner).RunAsync(job.ExtractionId, default));
        Assert.Equal(ExtractionStatus.NoDocuments, (await Status(f, job)).ExtractionStatus);
        f.Queue.Fail = false; await f.Dispatch(); Assert.Empty(f.Queue.Ids);
        Assert.Equal(DirectOutcome.AlreadyFinished, await Direct(f, runner).RunAsync(job.ExtractionId, default));
        Assert.Equal(DirectOutcome.NotFound, await Direct(f, runner).RunAsync(Guid.NewGuid(), default));
        Assert.Equal(1, runner.Calls);
    }

    [PostgresFact]
    public async Task DirectExecution_ContinuesWorkAbandonedByAStoppedWorker()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query()); await f.Dispatch();
        var abandoned = Guid.NewGuid();
        await using (var db = f.Db())
        {
            db.Attempts.Add(new() { Id = abandoned, ExtractionId = job.ExtractionId, Number = 1, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-30) }); await db.SaveChangesAsync();
            await db.Extractions.ExecuteUpdateAsync(s => s.SetProperty(x => x.JobStatus, JobStatus.Running).SetProperty(x => x.ActiveAttemptId, abandoned).SetProperty(x => x.AttemptCount, 1));
        }
        Assert.Equal(DirectOutcome.Finished, await Direct(f, new ScriptedRunner(ScriptedRunner.Success)).RunAsync(job.ExtractionId, default));
        var status = await Status(f, job); Assert.Equal(2, status.Attempts); Assert.Equal(JobStatus.Completed, status.JobStatus);
    }

    [PostgresFact]
    public async Task DirectExecution_NeverOpensASecondSessionForTheSameAccount()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query()); var runner = new ScriptedRunner(ScriptedRunner.Success);
        await using (var other = new Npgsql.NpgsqlConnection(f.Connection))
        {
            await other.OpenAsync(); Assert.True(await ExtractionLifecycle.TryLockTaxpayerAsync(other, job.TaxpayerId, default));
            Assert.Equal(DirectOutcome.Busy, await Direct(f, runner).RunAsync(job.ExtractionId, default)); Assert.Equal(0, runner.Calls);
            await using var release = new Npgsql.NpgsqlCommand("SELECT pg_advisory_unlock_all()", other); await release.ExecuteNonQueryAsync();
        }
        Assert.Equal(DirectOutcome.Finished, await Direct(f, runner).RunAsync(job.ExtractionId, default));
    }

    [PostgresFact]
    public async Task DirectExecution_RepeatsShortFailuresAndRespectsTheCaptchaWait()
    {
        await using var f = await Fixture.CreateAsync();
        var down = await f.Accept(Query()); var calls = 0;
        var recovering = new ScriptedRunner((query, token) => ++calls < 3 ? ScriptedRunner.PortalDown(query, token) : ScriptedRunner.Success(query, token));
        Assert.Equal(DirectOutcome.Finished, await Direct(f, recovering).RunAsync(down.ExtractionId, default));
        Assert.Equal(3, (await Status(f, down)).Attempts);

        var job = await f.Accept(Query("reliable-b", "1790099999001")); var captcha = new ScriptedRunner(ScriptedRunner.Captcha);
        Assert.Equal(DirectOutcome.Waiting, await Direct(f, captcha).RunAsync(job.ExtractionId, default));
        Assert.Equal(DirectOutcome.Waiting, await Direct(f, captcha).RunAsync(job.ExtractionId, default));
        Assert.Equal(1, captcha.Calls);
        // The normal worker takes it from there.
        var published = f.Queue.Ids.Count; await EndWait(f, job.ExtractionId); await f.Dispatch(); Assert.Equal(published + 1, f.Queue.Ids.Count);
    }

    [PostgresFact]
    public async Task AdditiveMigration_KeepsEarlierExtractionsWithoutInventingReasons()
    {
        await using var f = await Fixture.CreateAsync(); var job = await f.Accept(Query());
        await using var db = f.Db();
        await db.GetService<IMigrator>().MigrateAsync("20261013044123_SelectedFailureRetries"); await db.Database.MigrateAsync();
        var record = await db.Extractions.SingleAsync(x => x.Id == job.ExtractionId);
        Assert.Null(record.FailureCode); Assert.Null(record.NextRetryAt); Assert.Equal(JobStatus.Queued, record.JobStatus); Assert.NotNull(record.EncryptedPassword);
    }

    [Theory]
    [InlineData(typeof(TimeoutException), "portalUnavailable")]
    [InlineData(typeof(InvalidOperationException), "interrupted")]
    public void UnexpectedErrors_AreClassifiedWithoutTheirMessage(Type type, string code) =>
        Assert.Equal(code, ExtractionFailures.Classify((Exception)Activator.CreateInstance(type, "private detail")!));

    private sealed class ScriptedRunner(Func<ReceivedDocumentsQuery, CancellationToken, Task<ReceivedDocumentsResponse>> script) : IReceivedExtractionRunner
    {
        public int Calls { get; private set; }
        public Task<ReceivedDocumentsResponse> RunAsync(ReceivedDocumentsQuery query, IExtractionProgress progress, CancellationToken token) { Calls++; return script(query, token); }
        public static Task<ReceivedDocumentsResponse> Captcha(ReceivedDocumentsQuery query, CancellationToken token) => Task.FromResult(new ReceivedDocumentsResponse
        { CompanyId = query.CompanyId, TaxpayerId = query.User, AccumulateDocuments = false, FailureCode = "captchaRejected", Interruption = ExtractionErrorCode.CaptchaRejected });
        public static Task<ReceivedDocumentsResponse> Success(ReceivedDocumentsQuery query, CancellationToken token)
        {
            var response = new ReceivedDocumentsResponse { CompanyId = query.CompanyId, TaxpayerId = query.User, AccumulateDocuments = false, QuerySucceeded = true, Status = ExtractionStatus.NoDocuments };
            response.Pagination.Status = PaginationStatus.Completed; return Task.FromResult(response);
        }
        public static async Task<ReceivedDocumentsResponse> Hang(ReceivedDocumentsQuery query, CancellationToken token) { await Task.Delay(Timeout.Infinite, token); return null!; }
        public static Task<ReceivedDocumentsResponse> PortalDown(ReceivedDocumentsQuery query, CancellationToken token) => throw new TimeoutException("private detail");
    }
}
