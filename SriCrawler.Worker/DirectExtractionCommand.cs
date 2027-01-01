using System.Globalization;
using DescagaCompronanteSRI.Jobs;
using DescagaCompronanteSRI.Models.Dtos;
using DescagaCompronanteSRI.Models.Enums;
using DescagaCompronanteSRI.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

/// <summary>Comando de emergencia: ejecuta una extracción sin la cola. Solo escribe en la consola de quien lo usa.</summary>
internal static class DirectExtractionCommand
{
    public const string Usage = """
        Uso:
          --extract          Pide los datos y extrae comprobantes recibidos en este momento, sin usar la cola.
          --run <ID>         Ejecuta en este momento una extracción ya solicitada que no avanza.
        """;

    public static bool IsRequested(string[] args) => args.Contains("--extract") || args.Contains("--run");

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        await using var scope = services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IExtractionJobs>();
        try
        {
            Guid id;
            if (args is ["--run", var value])
            {
                if (!Guid.TryParse(value, out id)) { Console.Error.WriteLine("El ID de la extracción no es válido."); return 64; }
            }
            else if (args is ["--extract"])
            {
                var query = Ask();
                var accepted = await jobs.AcceptAsync(query, null, stop.Token);
                id = accepted.ExtractionId;
                Console.WriteLine($"Extracción registrada: {id}");
            }
            else { Console.Error.WriteLine(Usage); return 64; }

            using var finished = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var progress = ReportAsync(services, id, finished.Token);
            DirectOutcome outcome;
            try { outcome = await scope.ServiceProvider.GetRequiredService<DirectExtraction>().RunAsync(id, stop.Token); }
            finally { finished.Cancel(); await progress; }
            return await SummarizeAsync(services, id, outcome);
        }
        catch (OperationCanceledException)
        { Console.Error.WriteLine("Detenida. Los documentos confirmados se conservan y el worker normal la continuará cuando esté encendido."); return 130; }
        catch (EndOfStreamException) { Console.Error.WriteLine("Faltan datos para iniciar la extracción."); return 64; }
        catch (WorkloadLimitExceededException)
        { Console.Error.WriteLine("La empresa llegó a su límite de extracciones pendientes. Ejecuta una de ellas con --run <ID>."); return 1; }
        catch (Exception e) when (e is PersistenceUnavailableException or Npgsql.NpgsqlException or InvalidOperationException { InnerException: Npgsql.NpgsqlException })
        { Console.Error.WriteLine("No se pudo usar PostgreSQL. Este comando no depende de la cola, pero sí de la base de datos."); return 1; }
    }

    private static ReceivedDocumentsQuery Ask()
    {
        var company = Prompt("ID de la empresa", x => System.Text.RegularExpressions.Regex.IsMatch(x, StorageIdentityRules.CompanyIdPattern) && x.Length <= 64 ? x : null);
        var user = Prompt("RUC o cédula", x => SriRequestValidator.TryNormalizeTaxpayerId(x, out var id, out _) ? id : null);
        var password = Prompt("Clave del SRI (no se muestra)", x => x.Length is > 0 and <= 128 ? x : null, hidden: true);
        var year = Prompt("Año", x => int.TryParse(x, out var y) && y is >= 2000 and <= 2100 ? x : null);
        var month = Prompt("Mes (1 a 12)", x => int.TryParse(x, out var m) && m is >= 1 and <= 12 ? x : null);
        var day = Prompt("Día (0 = todo el mes)", x => int.TryParse(x, out var d) &&
            SriRequestValidator.TryValidateReceivedDate(year, int.Parse(month, CultureInfo.InvariantCulture), d, out _, out _) ? x : null);
        var type = Prompt("Tipo: 1 factura, 2 liquidación de compra, 3 nota de crédito, 4 nota de débito, 5 retención, 6 guía de remisión",
            x => x is "1" or "2" or "3" or "4" or "5" or "6" ? x : null);
        var format = Prompt("Formato (xml o pdf)", x => Enum.TryParse<DownloadFormat>(x, true, out var f) && Enum.IsDefined(f) && !int.TryParse(x, out _) ? x : null);
        return new()
        {
            CompanyId = company, User = user, Password = password, Year = int.Parse(year, CultureInfo.InvariantCulture),
            Month = int.Parse(month, CultureInfo.InvariantCulture), Day = int.Parse(day, CultureInfo.InvariantCulture), DownloadPolicy = DownloadPolicy.ReuseValid,
            DocumentType = type switch { "1" => DocumentType.Invoice, "2" => DocumentType.PurchaseSettlement, "3" => DocumentType.CreditNote,
                "4" => DocumentType.DebitNote, "5" => DocumentType.Withholding, _ => DocumentType.RemissionGuide },
            DownloadFormat = Enum.Parse<DownloadFormat>(format, true)
        };
    }

    private static string Prompt(string label, Func<string, string?> accept, bool hidden = false)
    {
        while (true)
        {
            Console.Write(label + ": ");
            var text = hidden && !Console.IsInputRedirected ? ReadHidden() : Console.ReadLine() ?? throw new EndOfStreamException();
            if (accept(hidden ? text : text.Trim()) is { } value) return value;
            Console.WriteLine("  Valor no válido.");
        }
    }

    private static string ReadHidden()
    {
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return text.ToString(); }
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
    }

    private static async Task ReportAsync(IServiceProvider services, Guid id, CancellationToken token)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew(); ExtractionStage? stage = null; var shown = 0;
        try
        {
            while (true)
            {
                await Task.Delay(1000, token);
                var status = await StatusAsync(services, id, token);
                if (status is null || status.JobStatus != JobStatus.Running) continue;
                if (status.Stage != stage)
                    Console.WriteLine($"[{timer.Elapsed:mm\\:ss}] {status.Stage switch { ExtractionStage.Login => "Iniciando sesión en el SRI", ExtractionStage.PortalAccess => "Abriendo comprobantes recibidos",
                        ExtractionStage.Query => "Consultando el período", ExtractionStage.Processing => "Descargando", _ => "Preparando" }}");
                if (status.DiscoveredCount >= shown + 25) { shown = status.DiscoveredCount; Console.WriteLine($"[{timer.Elapsed:mm\\:ss}] {shown} de {status.Pagination.ReportedTotalCount?.ToString(CultureInfo.InvariantCulture) ?? "?"}"); }
                stage = status.Stage;
            }
        }
        catch (Exception) { /* The final summary reports the outcome. */ }
    }

    private static async Task<ExtractionSummary?> StatusAsync(IServiceProvider services, Guid id, CancellationToken token)
    {
        await using var scope = services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<DescagaCompronanteSRI.Persistence.CrawlerDbContext>>().CreateDbContextAsync(token);
        var company = (await db.Extractions.FindAsync([id], token))?.CompanyId;
        return company is null ? null : await scope.ServiceProvider.GetRequiredService<IExtractionJobs>().GetAsync(id, company, token);
    }

    private static async Task<int> SummarizeAsync(IServiceProvider services, Guid id, DirectOutcome outcome)
    {
        if (outcome == DirectOutcome.NotFound) { Console.Error.WriteLine("No existe una extracción con ese ID."); return 64; }
        var status = (await StatusAsync(services, id, default))!;
        if (outcome == DirectOutcome.Busy)
        {
            Console.Error.WriteLine("Otro proceso está usando esta cuenta o el turno de la empresa. Detén el worker y repite:\n" +
                $"  docker compose --env-file .env.jobs stop worker\n  docker compose --env-file .env.jobs run --rm worker --run {id}");
            return 2;
        }
        if (outcome == DirectOutcome.Waiting)
        {
            Console.WriteLine($"El SRI pidió un CAPTCHA. Se puede repetir después de las {status.NextRetryAt?.ToOffset(TimeSpan.FromHours(-5)):HH:mm} (hora de Ecuador); si el worker está encendido, lo hará solo.");
            return 2;
        }
        var ok = status.ExtractionStatus is ExtractionStatus.Completed or ExtractionStatus.NoDocuments;
        Console.WriteLine(status.ExtractionStatus switch
        {
            ExtractionStatus.Completed => $"Lista: {status.DownloadedCount} documentos disponibles ({status.NewlyDownloadedCount} nuevos, {status.ReusedCount} ya guardados).",
            ExtractionStatus.NoDocuments => "Lista: el SRI no tiene documentos para ese período.",
            ExtractionStatus.Partial => $"Incompleta: {status.DownloadedCount} disponibles y {status.FailedCount} con error.",
            _ => "No se pudo completar."
        });
        if (Reason(status.FailureCode) is { } reason) Console.WriteLine("Motivo: " + reason);
        Console.WriteLine($"ID: {id}");
        return ok ? 0 : 1;
    }

    private static string? Reason(string? code) => code switch
    {
        null => null,
        "credentialsRejected" => "el SRI rechazó el usuario o la clave.",
        "accountLocked" => "el SRI indica que la cuenta está bloqueada.",
        "loginFailed" => "el SRI rechazó el inicio de sesión.",
        "captchaRejected" => "el SRI rechazó el CAPTCHA.",
        "sessionExpired" => "el SRI cerró la sesión varias veces.",
        "portalUnavailable" => "el SRI no respondió a tiempo.",
        "extractionStalled" => "la extracción dejó de avanzar.",
        _ => code
    };
}
