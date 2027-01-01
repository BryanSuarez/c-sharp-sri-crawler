# Extraction reliability

How a received-document extraction behaves when SRI interrupts it, and how the API explains it. Issued documents and the synchronous mode keep their behavior.

## What the status reports

`GET /api/received-documents/extractions/{id}` adds three fields. They are `null` when there is nothing to explain.

| Field | Meaning |
|---|---|
| `failureCode` | Why the extraction failed, or why it is waiting to run again. Translate it by code. |
| `failureMessage` | Short English description of the code. |
| `nextRetryAt` | When a deliberate wait ends. Only present while `jobStatus` is `retrying` after a CAPTCHA. |

| `failureCode` | What happened | What the crawler does |
|---|---|---|
| `credentialsRejected` | SRI rejected the user or password | Stops. It never repeats rejected credentials |
| `accountLocked` | SRI reports a locked or disabled account | Stops |
| `loginFailed` | SRI rejected the login without an identifiable reason | Stops |
| `captchaRejected` | SRI rejected the CAPTCHA in the four query attempts | Waits 5 minutes, 30 minutes and 2 hours, then stops |
| `sessionExpired` | SRI ended the session | Signs in again up to two times within the same attempt and continues |
| `portalUnavailable` | SRI did not answer in time | Repeats after 30 and 120 seconds, then stops |
| `extractionStalled` | Nothing advanced for `StallTimeoutSeconds` | Releases the worker and repeats like the previous one |
| `queryFailed`, `portalAccessFailed`, `downloadFailed` | The stage could not be completed | Stops; documents already confirmed are kept |
| `credentialsExpired` | The extraction waited longer than `CredentialLifetimeHours` | Stops |

`failureCode` also explains a `partial` extraction whose pages could not all be traversed. Errors of individual documents stay in the documents and errors endpoints.

## CAPTCHA

The crawler does not solve or avoid the CAPTCHA. When SRI keeps rejecting it, the extraction returns to the outbox with its encrypted credentials and leaves the queue, so it does not use the company's turn or the global capacity. It still counts as pending for the company and can be cancelled. If the wait would outlast the credentials, it stops immediately.

## Lost sessions

A session is considered lost when SRI answers with its login page, a redirect to it or `ViewExpiredException`. The document being requested is not marked as failed. After signing in again, confirmed files are found in storage and only the missing ones are downloaded.

Three consecutive failed downloads are also treated as a possible lost session, once per attempt. Later failures are recorded per document and never stop the rest.

## Time limits

- XML: 60 seconds per download attempt. Previously there was no limit.
- PDF: 40 seconds per attempt, and a check of the session before repeating.
- Progress: `ExtractionJobs__StallTimeoutSeconds` (default 600) without a stage, page, document or checkpoint releases the worker. Keep it above the longest bounded wait, about five minutes.
- Closing the browser is bounded, so a frozen Chrome does not hold the worker.

## Emergency extraction without the queue

The synchronous mode uses the same queue and worker as the asynchronous one, so it does not help when they are blocked. This command runs one extraction immediately in its own process. It needs PostgreSQL and storage, but not Hangfire, the dispatcher or the API.

```bash
docker compose --env-file .env.jobs stop worker
docker compose --env-file .env.jobs run --rm worker --extract      # asks for the data; the password is not shown
docker compose --env-file .env.jobs run --rm worker --run <ID>     # an extraction that was already requested
docker compose --env-file .env.jobs start worker
```

Stop the worker first when it is blocked: it may still own the account or the company turn, and the command never opens a second session for the same account. Results, attempts, limits and cancellation are the usual ones, and the extraction is visible in the API. If the command stops halfway, the normal worker continues the extraction.

Exit codes: `0` completed or no documents, `1` failed or incomplete, `2` waiting for a CAPTCHA or account in use, `64` invalid arguments, `130` interrupted.

## Evidence shown with each result

- `businessName` comes from the SRI profile page after signing in. It is read without loading the page again.
- A PDF is `verified` when it contains the requested access key anywhere in its text, because SRI prints the key away from its label. Files stored with earlier validator versions are checked again the next time they are reused.

## Activation

Back up PostgreSQL, apply `ExtractionFailureReason` and restart the API and every worker together. The migration adds two nullable columns; earlier extractions keep `null` instead of an invented reason.
