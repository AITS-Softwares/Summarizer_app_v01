using System.Security.Claims;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Summarizer.Api.Contracts;
using Summarizer.Api.Data;
using Summarizer.Api.Models;
using Summarizer.Api.Services;

namespace Summarizer.Api.Controllers;

[ApiController]
[Route("api/screening")]
[Authorize(Policy = "ProcessingAdministration")]
public sealed class ScreeningController(AppDbContext db, DocumentTextExtractor textExtractor, ScreeningProcessorService processor, VisionScreeningExtractor visionExtractor, AzureDocumentIntelligenceService azureDocumentIntelligenceService, IConfiguration config, IWebHostEnvironment environment, AuditService audit, ILogger<ScreeningController> logger, ScreeningRunQueue queue) : ControllerBase
{
    [HttpGet("templates")]
    public async Task<IReadOnlyCollection<ScreeningTemplateResponse>> GetTemplates(CancellationToken token) =>
        await db.ScreeningTemplates.AsNoTracking().OrderByDescending(x => x.IsActive).ThenByDescending(x => x.CreatedAtUtc).ToListAsync(token).ContinueWith(task => (IReadOnlyCollection<ScreeningTemplateResponse>)task.Result.Select(ToResponse).ToArray(), token);

    [HttpPost("templates")]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<ActionResult<ScreeningTemplateResponse>> RegisterTemplate([FromForm] string name, [FromForm] string version, IFormFile file, CancellationToken token)
    {
        if (file is null || file.Length == 0 || !Path.GetExtension(file.FileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase)) return BadRequest("Choose an XLSX template.");
        TemplateDefinition definition;
        try { await using var input = file.OpenReadStream(); definition = processor.ReadTemplate(input); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException) { return BadRequest(e.Message); }
        var folder = StoragePath("templates"); Directory.CreateDirectory(folder); var path = Path.Combine(folder, $"{Guid.NewGuid():N}.xlsx");
        await using (var output = System.IO.File.Create(path)) await file.CopyToAsync(output, token);
        foreach (var item in await db.ScreeningTemplates.Where(x => x.IsActive).ToListAsync(token)) item.IsActive = false;
        var template = new ScreeningTemplate { Name = string.IsNullOrWhiteSpace(name) ? "World Check" : name.Trim(), Version = string.IsNullOrWhiteSpace(version) ? "v1" : version.Trim(), OriginalName = Path.GetFileName(file.FileName), StoragePath = path, WorksheetName = definition.WorksheetName, HeaderRowNumber = definition.HeaderRowNumber, RowsJson = ScreeningProcessorService.SerializeRows(definition.Rows) };
        db.ScreeningTemplates.Add(template); await db.SaveChangesAsync(token);
        await audit.RecordAsync("template.registered", targetType: "screening-template", targetId: template.Id.ToString(), detail: $"{template.Name} {template.Version}", cancellationToken: token);
        return Ok(ToResponse(template));
    }

    [HttpPost("runs")]
    [RequestSizeLimit(100 * 1024 * 1024)]
    public async Task<ActionResult<ScreeningRunResponse>> CreateRun([FromForm] Guid templateId, List<IFormFile> files, CancellationToken token)
    {
        var runStopwatch = Stopwatch.StartNew();
        var uploaded = files.Where(x => x.Length > 0).ToArray();
        if (uploaded.Length == 0) return BadRequest("Attach at least one source file.");
        var template = await db.ScreeningTemplates.SingleOrDefaultAsync(x => x.Id == templateId && x.IsActive, token);
        if (template is null) return BadRequest("Choose the active processing template.");
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var run = new ScreeningRun { TemplateId = template.Id, Template = template, CreatedByUserId = userId };
        var folder = StoragePath(Path.Combine("screening", "runs", run.Id.ToString("N"))); Directory.CreateDirectory(folder);
        var sources = new List<ScreeningSource>(); var scanned = new List<ScannedScreeningSource>(); var pdfSources = new List<ScannedScreeningSource>(); var sourceNames = new List<string>();
        foreach (var (file, index) in uploaded.Select((file, index) => (file, index)))
        {
            var name = Path.GetFileName(file.FileName); var path = Path.Combine(folder, $"{Guid.NewGuid():N}{Path.GetExtension(name)}");
            await using (var output = System.IO.File.Create(path)) await file.CopyToAsync(output, token);
            var extraction = await textExtractor.ExtractAsync(path, name, token);
            run.SourceFiles.Add(new ProcessingSourceFile { SourceFileIndex = index, OriginalName = name, StoredName = Path.GetFileName(path), StoragePath = path, ContentType = file.ContentType, SizeBytes = file.Length, Sha256 = await HashAsync(path, token), ExtractionStatus = extraction.Status, UploadedByUserId = userId });
            sources.Add(new ScreeningSource(index, name, extraction.Text, extraction.Status)); sourceNames.Add(name);
            if (Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                var pdfSource = new ScannedScreeningSource(index, name, path);
                pdfSources.Add(pdfSource);
                if (extraction.Status == "ocr-required") scanned.Add(pdfSource);
            }
        }
        // Persist and acknowledge the upload before any AI work. The hosted worker continues safely after this request ends.
        run.SourceFilesJson = JsonSerializer.Serialize(sourceNames);
        run.Status = "queued";
        run.ProcessingMessage = "Queued for document processing…";
        db.ScreeningRuns.Add(run);
        await db.SaveChangesAsync(token);
        await audit.RecordAsync("screening.run.queued", targetType: "screening-run", targetId: run.Id.ToString(), detail: $"Template: {template.Name}; sources: {sourceNames.Count}", cancellationToken: token);
        foreach (var source in run.SourceFiles) await audit.RecordAsync("screening.source.uploaded", targetType: "processing-source-file", targetId: source.Id.ToString(), detail: $"Run: {run.Id}; file: {source.OriginalName}; SHA-256: {source.Sha256}", cancellationToken: token);
        await queue.EnqueueAsync(run.Id, token);
        return Accepted(ToResponse(run));
#pragma warning disable CS0162 // Legacy synchronous path retained temporarily for a safe rollback.
        var templateRows = ScreeningProcessorService.DeserializeRows(template.RowsJson);
        var pdfSourceIndexes = uploaded.Select((file, index) => (file, index))
            .Where(item => Path.GetExtension(item.file.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.index)
            .ToHashSet();
        var suggestions = processor.SuggestRows(templateRows, sources.Where(source => !pdfSourceIndexes.Contains(source.Index) && source.Status == "ready").ToArray()).ToList();
        string? message = null;
        foreach (var source in sources.Where(source => source.Status is "unsupported" or "failed"))
            message = string.Join(" ", new[] { message, $"{source.Name}: extraction status is {source.Status}; this file was not fully processed." }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var settings = await db.ProviderSettings.SingleAsync(x => x.Id == 1, token);
        // Reuse successful PDF results only within this run, where the template and settings are identical.
        var pdfResults = new Dictionary<string, IReadOnlyCollection<SuggestedScreeningRow>>(StringComparer.OrdinalIgnoreCase);
        if (settings.ScreeningProviderMode != "azure")
            foreach (var source in sources.Where(source => source.Status == "too-large"))
                message = string.Join(" ", new[] { message, $"{source.Name}: searchable text exceeds the processing limit; this file was not processed." }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (settings.ScreeningProviderMode == "azure")
        {
            foreach (var source in pdfSources)
            {
                var hash = run.SourceFiles.Single(item => item.SourceFileIndex == source.Index).Sha256;
                if (pdfResults.TryGetValue(hash, out var cached))
                {
                    suggestions.AddRange(cached.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name }));
                    continue;
                }
                var sourceStopwatch = Stopwatch.StartNew();
                var result = await azureDocumentIntelligenceService.ExtractScreeningAsync(source.StoragePath, source.Index, source.Name, templateRows, settings, token);
                logger.LogInformation("Screening source {SourceName} completed by Azure in {ElapsedMilliseconds} ms.", source.Name, sourceStopwatch.ElapsedMilliseconds);
                suggestions.AddRange(result.Suggestions);
                if (result.ConfigurationMessage is null) pdfResults[hash] = result.Suggestions;
                if (result.ConfigurationMessage is not null) message = string.Join(" ", new[] { message, $"{source.Name}: {result.ConfigurationMessage}" }.Where(value => !string.IsNullOrWhiteSpace(value)));
            }
        }
        else
        {
            foreach (var source in sources.Where(source => pdfSourceIndexes.Contains(source.Index) && source.Status == "ready"))
            {
                var hash = run.SourceFiles.Single(item => item.SourceFileIndex == source.Index).Sha256;
                if (pdfResults.TryGetValue(hash, out var cached))
                {
                    suggestions.AddRange(cached.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name }));
                    continue;
                }
                var imageSource = pdfSources.FirstOrDefault(item => item.Index == source.Index);
                var sourceStopwatch = Stopwatch.StartNew();
                var result = await visionExtractor.ExtractTextAsync(templateRows, source, settings, token, imageSource);
                logger.LogInformation("Screening source {SourceName} completed by text extraction in {ElapsedMilliseconds} ms.", source.Name, sourceStopwatch.ElapsedMilliseconds);
                if (result.ConfigurationMessage is null) { suggestions.AddRange(result.Suggestions); pdfResults[hash] = result.Suggestions; }
                else message = string.Join(" ", new[] { message, $"{source.Name}: {result.ConfigurationMessage}" }.Where(value => !string.IsNullOrWhiteSpace(value)));
            }
            foreach (var source in scanned)
            {
                var hash = run.SourceFiles.Single(item => item.SourceFileIndex == source.Index).Sha256;
                if (pdfResults.TryGetValue(hash, out var cached))
                {
                    suggestions.AddRange(cached.Select(row => row with { SourceFileIndex = source.Index, SourceFileName = source.Name }));
                    continue;
                }
                var sourceStopwatch = Stopwatch.StartNew();
                var result = await visionExtractor.ExtractAsync(templateRows, source, settings, token);
                logger.LogInformation("Screening source {SourceName} completed by vision extraction in {ElapsedMilliseconds} ms.", source.Name, sourceStopwatch.ElapsedMilliseconds);
                if (result.ConfigurationMessage is null) { suggestions.RemoveAll(x => x.SourceFileIndex == source.Index); suggestions.AddRange(result.Suggestions); pdfResults[hash] = result.Suggestions; } else message = string.Join(" ", new[] { message, $"{source.Name}: {result.ConfigurationMessage}" }.Where(value => !string.IsNullOrWhiteSpace(value)));
            }
        }
        run.SourceFilesJson = JsonSerializer.Serialize(sourceNames);
        run.Rows = suggestions.Select(x => new ScreeningRow { TemplateRowNumber = x.TemplateRowNumber, SourceFileIndex = x.SourceFileIndex, BolIndex = x.BolIndex, Heading = x.Heading, EntityName = x.EntityName, EntityTypeCode = x.EntityTypeCode, ExtractedFieldsJson = JsonSerializer.Serialize(CreateFields(x.EntityName, x.EntityTypeCode)), SourceFileName = x.SourceFileName, SourcePageNumber = x.SourcePageNumber, Confidence = x.Confidence, Status = x.Status }).ToList();
        run.ProcessingMessage = message; run.Status = message is null ? "completed" : "completed-with-ocr-warning";
        db.ScreeningRuns.Add(run); await db.SaveChangesAsync(token);
        await audit.RecordAsync("screening.run.created", targetType: "screening-run", targetId: run.Id.ToString(), detail: $"Template: {template.Name}; sources: {sourceNames.Count}", cancellationToken: token);
        foreach (var source in run.SourceFiles) await audit.RecordAsync("screening.source.uploaded", targetType: "processing-source-file", targetId: source.Id.ToString(), detail: $"Run: {run.Id}; file: {source.OriginalName}; SHA-256: {source.Sha256}", cancellationToken: token);
        logger.LogInformation("Screening run {RunId} completed in {ElapsedMilliseconds} ms for {SourceCount} source file(s), producing {RowCount} row(s).", run.Id, runStopwatch.ElapsedMilliseconds, sourceNames.Count, run.Rows.Count);
        return Ok(ToResponse(run));
#pragma warning restore CS0162
    }

    [HttpGet("runs")]
    public async Task<ActionResult<IReadOnlyCollection<ScreeningRunResponse>>> GetRuns(CancellationToken token)
    {
        var runs = await db.ScreeningRuns.AsNoTracking().Include(x => x.Template).Include(x => x.Rows).Include(x => x.SourceFiles).OrderByDescending(x => x.CreatedAtUtc).Take(100).ToListAsync(token);
        return Ok(runs.Select(ToResponse).ToArray());
    }
    [HttpGet("runs/{id:guid}")]
    public async Task<ActionResult<ScreeningRunResponse>> GetRun(Guid id, CancellationToken token)
    {
        var run = await db.ScreeningRuns.Include(x => x.Template).Include(x => x.Rows).Include(x => x.SourceFiles).SingleOrDefaultAsync(x => x.Id == id, token);
        return run is null ? NotFound() : Ok(ToResponse(run));
    }
    [HttpPost("runs/{id:guid}/cancel")]
    public async Task<ActionResult<ScreeningRunResponse>> CancelRun(Guid id, CancellationToken token)
    {
        var run = await db.ScreeningRuns.Include(x => x.Template).Include(x => x.Rows).Include(x => x.SourceFiles).SingleOrDefaultAsync(x => x.Id == id, token);
        if (run is null) return NotFound();
        if (run.Status is not ("queued" or "processing")) return Ok(ToResponse(run));
        run.Status = "cancelled";
        run.ProcessingMessage = "Processing was cancelled by the user. No completed workbook was created.";
        run.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token);
        queue.Cancel(id);
        await audit.RecordAsync("screening.run.cancelled", "cancelled", "screening-run", id.ToString(), "User cancelled processing", token);
        return Ok(ToResponse(run));
    }
    [HttpPatch("runs/{runId:guid}/rows/{rowId:guid}")]
    public async Task<ActionResult<ScreeningRunResponse>> UpdateRow(Guid runId, Guid rowId, UpdateScreeningRowRequest request, CancellationToken token)
    {
        var run = await db.ScreeningRuns.Include(x => x.Template).Include(x => x.Rows).Include(x => x.SourceFiles).SingleOrDefaultAsync(x => x.Id == runId, token); if (run is null) return NotFound();
        var row = run.Rows.SingleOrDefault(x => x.Id == rowId); if (row is null) return NotFound();
        row.EntityName = string.IsNullOrWhiteSpace(request.EntityName) ? null : request.EntityName.Trim(); row.EntityTypeCode = string.IsNullOrWhiteSpace(request.EntityTypeCode) ? null : request.EntityTypeCode.Trim().ToUpperInvariant();
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(row.ExtractedFieldsJson) ?? [];
        if (row.EntityName is null) fields.Remove("Name*"); else fields["Name*"] = row.EntityName;
        if (row.EntityTypeCode is null) fields.Remove("Entity Type*"); else fields["Entity Type*"] = row.EntityTypeCode;
        row.ExtractedFieldsJson = JsonSerializer.Serialize(fields); row.Status = string.IsNullOrWhiteSpace(request.Status) ? "needs-review" : request.Status; row.UpdatedAtUtc = DateTime.UtcNow; run.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token); await audit.RecordAsync("screening.row.updated", targetType: "screening-row", targetId: row.Id.ToString(), detail: $"Run: {run.Id}; status: {row.Status}", cancellationToken: token); return Ok(ToResponse(run));
    }
    [HttpPost("runs/{id:guid}/export")]
    public async Task<ActionResult> Export(Guid id, CancellationToken token)
    {
        var run = await db.ScreeningRuns.Include(x => x.Template).Include(x => x.Rows).SingleOrDefaultAsync(x => x.Id == id, token); if (run is null) return NotFound();
        var templateFilePath = ResolveTemplateFilePath(run.Template);
        if (templateFilePath is null)
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "The Excel template file is unavailable.", detail: "The template path saved for this run is no longer available, and the template file was not found in the current storage folder. Restore the uploaded template file to the configured storage/files/templates folder, then retry the download.");
        var output = processor.ExportCompletedTemplate(run.Template, run.Rows.ToArray(), StoragePath("screening/exports"), templateFilePath); run.OutputPath = output; run.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(token); await audit.RecordAsync("screening.run.downloaded", targetType: "screening-run", targetId: run.Id.ToString(), detail: run.Template.Name, cancellationToken: token); return PhysicalFile(output, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{run.Template.Name}-completed.xlsx");
    }
    private string StoragePath(string folder) => Path.GetFullPath(Path.Combine(config["Storage:FilesPath"] ?? "../../storage/files", folder), environment.ContentRootPath);
    private string? ResolveTemplateFilePath(ScreeningTemplate template)
    {
        if (System.IO.File.Exists(template.StoragePath)) return template.StoragePath;
        var storedFileName = Path.GetFileName(template.StoragePath);
        if (string.IsNullOrWhiteSpace(storedFileName)) return null;
        var relocatedPath = Path.Combine(StoragePath("templates"), storedFileName);
        return System.IO.File.Exists(relocatedPath) ? relocatedPath : null;
    }
    private static Dictionary<string, string> CreateFields(string? name, string? type) { var fields = new Dictionary<string, string>(); if (!string.IsNullOrWhiteSpace(name)) fields["Name*"] = name; if (!string.IsNullOrWhiteSpace(type)) fields["Entity Type*"] = type; return fields; }
    private static ScreeningTemplateResponse ToResponse(ScreeningTemplate x) => new(x.Id, x.Name, x.Version, x.OriginalName, x.WorksheetName, ScreeningProcessorService.DeserializeRows(x.RowsJson).Count, x.IsActive, x.CreatedAtUtc);
        private static ScreeningRunResponse ToResponse(ScreeningRun x) => new(x.Id, x.TemplateId, x.Template.Name, x.Status, x.ProcessingMessage, x.SourceFiles.Count > 0 ? x.SourceFiles.OrderBy(s => s.SourceFileIndex).Select(s => s.OriginalName).ToArray() : JsonSerializer.Deserialize<List<string>>(x.SourceFilesJson) ?? [], x.CreatedAtUtc, x.CreatedByUserId, x.Rows.OrderBy(r => r.SourceFileIndex).ThenBy(r => r.BolIndex).ThenBy(r => r.TemplateRowNumber).Select(r => new ScreeningRowResponse(r.Id, r.TemplateRowNumber, r.SourceFileIndex, r.Heading, r.EntityName, r.EntityTypeCode, JsonSerializer.Deserialize<Dictionary<string, string>>(r.ExtractedFieldsJson) ?? [], r.SourceFileName, r.SourcePageNumber, r.Confidence, r.Status, r.BolIndex)).ToArray());
    private static async Task<string> HashAsync(string path, CancellationToken token) { await using var input = System.IO.File.OpenRead(path); return Convert.ToHexString(await SHA256.HashDataAsync(input, token)); }
}
