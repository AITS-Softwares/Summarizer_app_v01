using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Summarizer.Api.Data;
using Summarizer.Api.Models;

namespace Summarizer.Api.Services;

public sealed class ScreeningRunQueue
{
    private readonly Channel<Guid> _items = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeRuns = new();
    public ValueTask EnqueueAsync(Guid runId, CancellationToken cancellationToken = default) => _items.Writer.WriteAsync(runId, cancellationToken);
    internal IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken) => _items.Reader.ReadAllAsync(cancellationToken);
    internal CancellationTokenSource Start(Guid runId, CancellationToken stoppingToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        if (!_activeRuns.TryAdd(runId, source)) throw new InvalidOperationException($"Screening run {runId} is already active.");
        return source;
    }
    internal void Complete(Guid runId, CancellationTokenSource source)
    {
        _activeRuns.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(runId, source));
        source.Dispose();
    }
    public bool Cancel(Guid runId) => _activeRuns.TryGetValue(runId, out var source) && TryCancel(source);
    public bool WasCancelled(Guid runId) => _activeRuns.TryGetValue(runId, out var source) && source.IsCancellationRequested;
    private static bool TryCancel(CancellationTokenSource source) { try { source.Cancel(); return true; } catch (ObjectDisposedException) { return false; } }
}

/// <summary>Processes saved screening runs outside the browser request so long OCR jobs are not terminated by IIS request limits.</summary>
public sealed class ScreeningRunBackgroundService(IServiceScopeFactory scopeFactory, ScreeningRunQueue queue, ILogger<ScreeningRunBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // An IIS recycle must not leave a saved run permanently marked as processing.
        using (var startupScope = scopeFactory.CreateScope())
        {
            var db = startupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recoverable = await db.ScreeningRuns.AsNoTracking()
                .Where(run => run.Status == "queued" || run.Status == "processing")
                .Select(run => run.Id).ToListAsync(stoppingToken);
            foreach (var runId in recoverable) await queue.EnqueueAsync(runId, stoppingToken);
        }

        await foreach (var runId in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var execution = queue.Start(runId, stoppingToken);
                try { await scope.ServiceProvider.GetRequiredService<ScreeningRunExecutor>().ExecuteAsync(runId, execution.Token); }
                finally { queue.Complete(runId, execution); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Background screening run {RunId} failed unexpectedly", runId); }
        }
    }
}

public sealed class ScreeningRunExecutor(
    AppDbContext db,
    DocumentTextExtractor textExtractor,
    ScreeningProcessorService processor,
    VisionScreeningExtractor visionExtractor,
    AzureDocumentIntelligenceService azureDocumentIntelligenceService,
    ScreeningExtractionCache extractionCache,
    ScreeningRunQueue queue,
    AuditService audit,
    ILogger<ScreeningRunExecutor> logger)
{
    private static readonly TimeSpan MaximumRunDuration = TimeSpan.FromMinutes(5);

    public async Task ExecuteAsync(Guid runId, CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        var run = await db.ScreeningRuns.Include(item => item.Template).Include(item => item.SourceFiles).Include(item => item.Rows)
            .SingleOrDefaultAsync(item => item.Id == runId, token);
        if (run is null || run.Status is "completed" or "completed-with-ocr-warning" or "cancelled") return;

        using var runDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        runDeadline.CancelAfter(MaximumRunDuration);
        var runToken = runDeadline.Token;

        try
        {
            run.Status = "processing"; run.ProcessingMessage = "Reading source documents…"; run.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(runToken);

            var sources = new List<ScreeningSource>();
            var scanned = new List<ScannedScreeningSource>();
            var pdfSources = new List<ScannedScreeningSource>();
            var orderedFiles = run.SourceFiles.OrderBy(item => item.SourceFileIndex).ToArray();
            foreach (var (file, position) in orderedFiles.Select((file, position) => (file, position)))
            {
                run.ProcessingMessage = $"Reading {file.OriginalName} ({position + 1} of {orderedFiles.Length})…";
                run.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(runToken);
                var extraction = await textExtractor.ExtractAsync(file.StoragePath, file.OriginalName, runToken);
                file.ExtractionStatus = extraction.Status;
                sources.Add(new ScreeningSource(file.SourceFileIndex, file.OriginalName, extraction.Text, extraction.Status));
                if (Path.GetExtension(file.OriginalName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var pdfSource = new ScannedScreeningSource(file.SourceFileIndex, file.OriginalName, file.StoragePath);
                    pdfSources.Add(pdfSource);
                    if (extraction.Status == "ocr-required") scanned.Add(pdfSource);
                }
            }

            var templateRows = ScreeningProcessorService.DeserializeRows(run.Template.RowsJson);
            var pdfIndexes = pdfSources.Select(item => item.Index).ToHashSet();
            var suggestions = processor.SuggestRows(templateRows, sources.Where(source => !pdfIndexes.Contains(source.Index) && source.Status == "ready").ToArray()).ToList();
            string? message = null;
            foreach (var source in sources.Where(source => source.Status is "unsupported" or "failed"))
                message = JoinMessage(message, $"{source.Name}: extraction status is {source.Status}; this file was not fully processed.");

            run.ProcessingMessage = "Extracting template fields…"; run.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(runToken);
            var settings = await db.ProviderSettings.SingleAsync(item => item.Id == 1, runToken);
            var cachedPdfResults = new Dictionary<string, IReadOnlyCollection<SuggestedScreeningRow>>(StringComparer.OrdinalIgnoreCase);

            if (settings.ScreeningProviderMode == "azure")
            {
                foreach (var (source, position) in pdfSources.Select((source, position) => (source, position)))
                {
                    run.ProcessingMessage = $"Extracting {source.Name} ({position + 1} of {pdfSources.Count})…";
                    run.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(runToken);
                    var hash = run.SourceFiles.Single(item => item.SourceFileIndex == source.Index).Sha256;
                    if (cachedPdfResults.TryGetValue(hash, out var cached)) { suggestions.AddRange(cached.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name })); continue; }
                    var persisted = await extractionCache.TryGetAsync(hash, run.Template.RowsJson, settings, runToken);
                    if (persisted is not null) { suggestions.AddRange(persisted.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name })); run.ProcessingMessage = $"Using saved extraction for {source.Name}; no additional processing is needed."; run.UpdatedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(runToken); continue; }
                    var result = await azureDocumentIntelligenceService.ExtractScreeningAsync(source.StoragePath, source.Index, source.Name, templateRows, settings, runToken);
                    suggestions.AddRange(result.Suggestions);
                    if (result.ConfigurationMessage is null) { cachedPdfResults[hash] = result.Suggestions; await extractionCache.StoreAsync(hash, run.Template.RowsJson, settings, result.Suggestions, runToken); } else message = JoinMessage(message, $"{source.Name}: {result.ConfigurationMessage}");
                }
            }
            else
            {
                var readablePdfSources = sources.Where(source => pdfIndexes.Contains(source.Index) && source.Status == "ready").ToArray();
                foreach (var (source, position) in readablePdfSources.Select((source, position) => (source, position)))
                {
                    run.ProcessingMessage = $"Extracting {source.Name} ({position + 1} of {readablePdfSources.Length})…";
                    run.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(runToken);
                    var hash = run.SourceFiles.Single(item => item.SourceFileIndex == source.Index).Sha256;
                    if (cachedPdfResults.TryGetValue(hash, out var cached)) { suggestions.AddRange(cached.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name })); continue; }
                    var persisted = await extractionCache.TryGetAsync(hash, run.Template.RowsJson, settings, runToken);
                    if (persisted is not null) { suggestions.AddRange(persisted.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name })); run.ProcessingMessage = $"Using saved extraction for {source.Name}; no additional processing is needed."; run.UpdatedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(runToken); continue; }
                    var imageSource = pdfSources.FirstOrDefault(item => item.Index == source.Index);
                    var result = await visionExtractor.ExtractTextAsync(templateRows, source, settings, runToken, imageSource);
                    if (result.ConfigurationMessage is null) { suggestions.AddRange(result.Suggestions); cachedPdfResults[hash] = result.Suggestions; await extractionCache.StoreAsync(hash, run.Template.RowsJson, settings, result.Suggestions, runToken); } else message = JoinMessage(message, $"{source.Name}: {result.ConfigurationMessage}");
                }
                foreach (var (source, position) in scanned.Select((source, position) => (source, position)))
                {
                    run.ProcessingMessage = $"Reading scanned pages in {source.Name} ({position + 1} of {scanned.Count})…";
                    run.UpdatedAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(runToken);
                    var hash = run.SourceFiles.Single(item => item.SourceFileIndex == source.Index).Sha256;
                    if (cachedPdfResults.TryGetValue(hash, out var cached)) { suggestions.AddRange(cached.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name })); continue; }
                    var persisted = await extractionCache.TryGetAsync(hash, run.Template.RowsJson, settings, runToken);
                    if (persisted is not null) { suggestions.AddRange(persisted.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name })); run.ProcessingMessage = $"Using saved extraction for {source.Name}; no additional processing is needed."; run.UpdatedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(runToken); continue; }
                    var result = await visionExtractor.ExtractAsync(templateRows, source, settings, runToken);
                    if (result.ConfigurationMessage is null) { suggestions.AddRange(result.Suggestions); cachedPdfResults[hash] = result.Suggestions; await extractionCache.StoreAsync(hash, run.Template.RowsJson, settings, result.Suggestions, runToken); } else message = JoinMessage(message, $"{source.Name}: {result.ConfigurationMessage}");
                }
            }

            run.Rows.Clear();
            foreach (var row in suggestions)
                run.Rows.Add(new ScreeningRow { TemplateRowNumber = row.TemplateRowNumber, SourceFileIndex = row.SourceFileIndex, BolIndex = row.BolIndex, Heading = row.Heading, EntityName = row.EntityName, EntityTypeCode = row.EntityTypeCode, ExtractedFieldsJson = JsonSerializer.Serialize(CreateFields(row)), SourceFileName = row.SourceFileName, SourcePageNumber = row.SourcePageNumber, Confidence = row.Confidence, Status = row.Status });
            run.ProcessingMessage = message;
            run.Status = message is null ? "completed" : "completed-with-ocr-warning";
            run.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(runToken);
            await audit.RecordAsync("screening.run.completed", targetType: "screening-run", targetId: run.Id.ToString(), detail: $"{run.Rows.Count} rows in {stopwatch.ElapsedMilliseconds} ms", cancellationToken: runToken);
            logger.LogInformation("Background screening run {RunId} completed in {ElapsedMilliseconds} ms.", run.Id, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (queue.WasCancelled(runId))
        {
            logger.LogInformation("Screening run {RunId} was cancelled by the user", runId);
            run.Status = "cancelled"; run.ProcessingMessage = "Processing was cancelled by the user. No completed workbook was created."; run.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await audit.RecordAsync("screening.run.cancelled", "cancelled", "screening-run", runId.ToString(), "User cancelled processing", CancellationToken.None);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Screening run {RunId} exceeded the {MaximumMinutes}-minute safety limit", runId, MaximumRunDuration.TotalMinutes);
            run.Status = "failed"; run.ProcessingMessage = $"Processing exceeded the {MaximumRunDuration.TotalMinutes:0}-minute safety limit and was stopped. Retry after checking the OCR provider; no partial workbook was saved."; run.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await audit.RecordAsync("screening.run.failed", "failed", "screening-run", runId.ToString(), "Processing safety limit exceeded", CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Screening run {RunId} failed", runId);
            run.Status = "failed"; run.ProcessingMessage = "Processing could not be completed. Retry the run or contact an administrator with the processing time."; run.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await audit.RecordAsync("screening.run.failed", "failed", "screening-run", runId.ToString(), "Background processing error", CancellationToken.None);
        }
    }

    private static string JoinMessage(string? current, string next) => string.Join(" ", new[] { current, next }.Where(value => !string.IsNullOrWhiteSpace(value)));
    private static Dictionary<string, string> CreateFields(SuggestedScreeningRow row)
    {
        var fields = row.Fields is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(row.Fields, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(row.EntityName)) fields["Name*"] = row.EntityName;
        if (!string.IsNullOrWhiteSpace(row.EntityTypeCode)) fields["Entity Type*"] = row.EntityTypeCode;
        return fields;
    }
}
