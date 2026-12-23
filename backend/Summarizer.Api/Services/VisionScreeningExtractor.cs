using System.Text.Json;
using System.Diagnostics;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using Summarizer.Api.Models;

namespace Summarizer.Api.Services;

public sealed record ScannedScreeningSource(int Index, string Name, string StoragePath);
public sealed record VisionScreeningOutcome(IReadOnlyCollection<SuggestedScreeningRow> Suggestions, string? ConfigurationMessage);

public sealed class VisionScreeningExtractor(
    AiProviderService aiProviderService,
    IConfiguration configuration,
    ILogger<VisionScreeningExtractor> logger)
{
    // Supports long multi-document PDFs such as 189-page case files while bounding image memory.
    private const int MaximumPages = 250;
    private const int MaximumImageBytes = 192 * 1024 * 1024;
    // Page-role classification only needs layout-level detail. Larger batches and two concurrent
    // requests cut Claude round trips without changing the high-detail field extraction prompts.
    private const int BolDetectionBatchSize = 12;
    private const int BolDetectionRenderDpi = 72;
    private const int FieldExtractionRenderDpi = 120;
    private const int MaximumParallelClaudeRequests = 2;
    // One image set is attached to every batch. Twenty fields matches the Azure query-field batch size
    // and avoids re-sending the same scanned pages for an unnecessary fourth request on normal templates.
    private const int ExtractionFieldBatchSize = 20;
    private const int SharedContextPageCount = 6;
    // This is deliberately strict: agents and stamp companies are frequently printed more prominently than the carrier.
    private const string CarrierNameInstruction = "For CARRIER NAME, copy the legal carrier explicitly identified by 'CARRIER:', 'CARRIER NAME:', or wording such as 'on behalf of the Carrier <name>'. This has priority over every other company. A company identified by 'by agent', 'as agent', 'for', 'signed by', a stamp, or a signature block is an agent/signatory and must never be returned as the carrier. If no carrier is explicitly named, use the exact carrier masthead/logo only when it is unambiguous; otherwise return an empty value. Do not use the vessel, shipper, consignee, freight forwarder, or agent. Example: 'Signed on behalf of the Carrier MSC Mediterranean Shipping Company S.A. by As Agent For PT Acintya Global Logistik' means CARRIER NAME is 'MSC Mediterranean Shipping Company S.A.', never 'PT Acintya Global Logistik'.";
    private static readonly HashSet<string> SharedHeadingNames = new(StringComparer.Ordinal)
    {
        "REMITTERSNAME", "BENEFICIARYSNAME", "DIRECTOR", "LOCALINVOICEBILLTO",
        "NAMEOFTHEPROPRIETORSHIPFIRM", "NAMEOFSIGNATORYCA"
    };
    private static readonly HashSet<string> FullDocumentSharedHeadingNames = new(StringComparer.Ordinal)
    {
        "DIRECTOR", "NAMEOFTHEPROPRIETORSHIPFIRM", "NAMEOFSIGNATORYCA"
    };
    private static readonly HashSet<string> StampBlockHeadingNames = new(StringComparer.Ordinal)
    {
        "CARRIERAGENT", "SHIPPINGAGENT", "AGENTNAME", "STAMPORGANISATION", "STAMPORGANIZATION",
        "SIGNATURE", "SIGNATORY", "SIGNATORYNAME", "AUTHORIZEDSIGNATORY"
    };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex PageMarkerPattern = new(@"(?m)^--- Page (?<page>\d+) ---\s*(?:\r?\n|$)", RegexOptions.Compiled);

    public async Task<VisionScreeningOutcome> ExtractAsync(
        IReadOnlyCollection<TemplateRowDefinition> templateRows,
        ScannedScreeningSource source,
        ProviderSettings settings,
        CancellationToken cancellationToken)
    {
        // First locate BOL boundaries using inexpensive 72-DPI page images. High-detail images
        // are rendered only after the candidate BOL pages are known.
        var detectionPageResult = await ExtractPageImages([source], cancellationToken, BolDetectionRenderDpi);
        if (detectionPageResult.ConfigurationMessage is not null)
            return new VisionScreeningOutcome([], detectionPageResult.ConfigurationMessage);
        var detectionPages = detectionPageResult.Pages;
        if (detectionPages.Count == 0)
        {
            return new VisionScreeningOutcome([], "The PDF renderer could not create page images. Install Poppler (pdftoppm) or configure Ocr:PdfToImageCommand, then process the document again.");
        }
        if (detectionPages.Count == 1)
        {
            var singlePageResult = await ExtractPageImages([source], cancellationToken, FieldExtractionRenderDpi);
            if (singlePageResult.ConfigurationMessage is not null) return new VisionScreeningOutcome([], singlePageResult.ConfigurationMessage);
            var singlePages = singlePageResult.Pages;
            var singlePageOutcome = await ExtractMultipleBolsFromPageAsync(templateRows, source, settings, singlePages[0], cancellationToken);
            if (singlePageOutcome.ConfigurationMessage is not null) return singlePageOutcome;
            var singlePageSharedRows = GetSharedRows(templateRows);
            var singlePageShared = await ExtractSharedRowsFromImagesAsync(singlePageSharedRows, source.Name, settings, singlePages, cancellationToken);
            if (singlePageShared.ConfigurationMessage is not null) return new VisionScreeningOutcome([], singlePageShared.ConfigurationMessage);
            var bolCount = singlePageOutcome.Suggestions.Select(row => row.BolIndex).Distinct().Count();
            return new VisionScreeningOutcome(ApplySharedRows(singlePageOutcome.Suggestions, singlePageSharedRows, singlePageShared.Values, source.Index, source.Name, bolCount), null);
        }

        var split = await FindBolsAsync(source, settings, detectionPages, cancellationToken);
        if (split.ConfigurationMessage is not null)
            return new VisionScreeningOutcome([], split.ConfigurationMessage);
        var pageResult = await ExtractPageImages([source], cancellationToken, FieldExtractionRenderDpi);
        if (pageResult.ConfigurationMessage is not null) return new VisionScreeningOutcome([], pageResult.ConfigurationMessage);
        var pages = pageResult.Pages;
        var bols = split.Segments;
        var suggestions = new List<SuggestedScreeningRow>();
        var sharedRows = GetSharedRows(templateRows);
        var shared = await ExtractSharedRowsFromImagesAsync(sharedRows, source.Name, settings, pages, cancellationToken);
        if (shared.ConfigurationMessage is not null) return new VisionScreeningOutcome([], shared.ConfigurationMessage);
        for (var i = 0; i < bols.Count; i++)
        {
            var pageNumbers = bols[i].ToHashSet();
            var bolPages = pages.Where(page => pageNumbers.Contains(page.PageNumber)).ToArray();
            var outcome = await ExtractBolAsync(templateRows, source, settings, bolPages, i + 1, cancellationToken);
            if (outcome.ConfigurationMessage is not null) return new VisionScreeningOutcome([], outcome.ConfigurationMessage);
            suggestions.AddRange(outcome.Suggestions);
        }
        return new VisionScreeningOutcome(ApplySharedRows(suggestions, sharedRows, shared.Values, source.Index, source.Name, bols.Count), null);
    }

    private async Task<VisionScreeningOutcome> ExtractMultipleBolsFromPageAsync(
        IReadOnlyCollection<TemplateRowDefinition> templateRows,
        ScannedScreeningSource source,
        ProviderSettings settings,
        PageImage page,
        CancellationToken cancellationToken)
    {
        var values = new List<VisionRowValue>();
        foreach (var rowBatch in templateRows.Chunk(5))
        {
            var result = await aiProviderService.AnalyzeImagesAsync(
                settings,
                settings.ScreeningProviderMode,
                BuildSinglePageBolPrompt(rowBatch, source.Name, page.PageNumber),
                [page.Image],
                cancellationToken);
            if (result.RequiresConfiguration) return new VisionScreeningOutcome([], result.Content);
            values.AddRange(ParseValues(result.Content));
        }

        var validValues = values
            .Where(value => value.BolIndex > 0 && templateRows.Any(row => row.RowNumber == value.TemplateRowNumber))
            .GroupBy(value => (value.BolIndex, value.TemplateRowNumber))
            .Select(group => group.First())
            .ToArray();
        if (validValues.Length == 0)
            return new VisionScreeningOutcome([], "The scanned page was read but no BOL fields could be extracted. Check the selected vision model and retry.");

        var suggestions = validValues.Select(value =>
        {
            var row = templateRows.First(item => item.RowNumber == value.TemplateRowNumber);
            var name = value.EntityName?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                return new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, null, null, source.Name, page.PageNumber, 0m, "not-found", BolIndex: value.BolIndex);

            var type = NormalizeEntityType(value.EntityTypeCode) ?? ScreeningProcessorService.InferEntityType(row.Heading);
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Name*"] = name, ["Entity Type*"] = type };
            return new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, name, type, source.Name, page.PageNumber, Math.Clamp(value.Confidence ?? 0.7m, 0m, 1m), "needs-review", fields, value.BolIndex);
        }).ToArray();

        var bolIndexes = validValues.Select(value => value.BolIndex).Distinct().Order().ToArray();
        return new VisionScreeningOutcome(bolIndexes.SelectMany(bolIndex => templateRows.Select(row =>
        {
            var found = suggestions.FirstOrDefault(item => item.BolIndex == bolIndex && item.TemplateRowNumber == row.RowNumber);
            return found ?? new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, null, null, source.Name, page.PageNumber, 0m, "not-found", BolIndex: bolIndex);
        })).ToArray(), null);
    }

    public async Task<VisionScreeningOutcome> ExtractTextAsync(
        IReadOnlyCollection<TemplateRowDefinition> templateRows,
        ScreeningSource source,
        ProviderSettings settings,
        CancellationToken cancellationToken,
        ScannedScreeningSource? imageSource = null)
    {
        if (string.IsNullOrWhiteSpace(source.Text))
            return new VisionScreeningOutcome([], "The PDF did not contain readable text for BOL extraction.");

        var textPages = SplitTextPages(source.Text);
        (IReadOnlyList<IReadOnlyList<int>> Segments, string? ConfigurationMessage) segments;
        if (textPages.Count > 1)
        {
            segments = await FindBolSegmentsFromTextAsync(source, settings, textPages, cancellationToken);
        }
        else
        {
            IReadOnlyList<IReadOnlyList<int>> singleSegment = new IReadOnlyList<int>[] { new[] { textPages.Keys.FirstOrDefault(1) } };
            segments = (singleSegment, null);
        }
        if (segments.ConfigurationMessage is not null) return new VisionScreeningOutcome([], segments.ConfigurationMessage);

        var sharedRows = GetSharedRows(templateRows);
        var shared = await ExtractSharedRowsFromTextAsync(sharedRows, source.Name, settings, textPages, cancellationToken);
        if (shared.ConfigurationMessage is not null) return new VisionScreeningOutcome([], shared.ConfigurationMessage);

        var suggestions = new List<SuggestedScreeningRow>();
        for (var index = 0; index < segments.Segments.Count; index++)
        {
            var bolIndex = index + 1;
            var pageNumbers = segments.Segments[index];
            var bolText = string.Join(Environment.NewLine, pageNumbers.Select(page => $"--- Page {page} ---{Environment.NewLine}{textPages[page]}"));
            var result = await aiProviderService.AnalyzeAsync(
                settings,
                settings.ScreeningProviderMode,
                BuildTextPrompt(templateRows, source.Name, bolIndex, pageNumbers),
                bolText,
                cancellationToken);
            if (result.RequiresConfiguration) return new VisionScreeningOutcome([], result.Content);

            var values = ParseValues(result.Content)
                .Where(value => templateRows.Any(row => row.RowNumber == value.TemplateRowNumber))
                .GroupBy(value => value.TemplateRowNumber)
                .Select(group => group.First())
                .ToArray();
            if (values.Length == 0)
            {
                logger.LogWarning("Text extraction returned no valid BOL {Bol} rows for {Document}. Response prefix: {Response}", bolIndex, source.Name, result.Content[..Math.Min(result.Content.Length, 300)]);
                return new VisionScreeningOutcome([], $"The text in BOL {bolIndex} was read but its template fields could not be extracted. No partial result was saved.");
            }

            suggestions.AddRange(templateRows.Select(row =>
            {
                var value = values.FirstOrDefault(item => item.TemplateRowNumber == row.RowNumber);
                var entityName = value?.EntityName?.Trim();
                int? pageNumber = value?.SourcePageNumber is int reported && pageNumbers.Contains(reported) ? reported : null;
                if (string.IsNullOrWhiteSpace(entityName))
                    return new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, null, null, source.Name, pageNumber, 0m, "not-found", BolIndex: bolIndex);

                var entityType = NormalizeEntityType(value?.EntityTypeCode) ?? ScreeningProcessorService.InferEntityType(row.Heading);
                var fields = CreateFields(entityName, entityType, value?.Fields);
                return new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, entityName, entityType, source.Name, pageNumber, Math.Clamp(value?.Confidence ?? 0.7m, 0m, 1m), "needs-review", fields, bolIndex);
            }));
        }
        if (imageSource is not null)
            await ExtractCarrierLogoTextFromImagesAsync(templateRows, source, imageSource, settings, segments.Segments, suggestions, cancellationToken);

        return new VisionScreeningOutcome(ApplySharedRows(suggestions, sharedRows, shared.Values, source.Index, source.Name, segments.Segments.Count), null);
    }

    private async Task ExtractCarrierLogoTextFromImagesAsync(
        IReadOnlyCollection<TemplateRowDefinition> templateRows, ScreeningSource source,
        ScannedScreeningSource imageSource, ProviderSettings settings,
        IReadOnlyList<IReadOnlyList<int>> bolSegments, List<SuggestedScreeningRow> suggestions,
        CancellationToken cancellationToken)
    {
        var logoRows = templateRows.Where(row => NormalizeHeading(row.Heading) == "CARRIERLOGOTEXT").ToArray();
        if (logoRows.Length == 0) return;

        var rendered = await ExtractPageImages([imageSource], cancellationToken);
        if (rendered.ConfigurationMessage is not null)
        {
            logger.LogWarning("Carrier logo text image inspection was skipped for {Document}: {Message}", source.Name, rendered.ConfigurationMessage);
            return;
        }

        var imagesByPage = rendered.Pages.ToDictionary(page => page.PageNumber);
        foreach (var logoRow in logoRows)
        foreach (var (bolPages, index) in bolSegments.Select((pages, index) => (pages, index)))
        {
            var firstPage = bolPages.FirstOrDefault();
            if (firstPage == 0 || !imagesByPage.TryGetValue(firstPage, out var pageImage)) continue;
            var result = await aiProviderService.AnalyzeImagesAsync(settings, settings.ScreeningProviderMode,
                BuildCarrierLogoTextPrompt(logoRow, source.Name, index + 1, firstPage), [pageImage.Image], cancellationToken);
            if (result.RequiresConfiguration)
            {
                logger.LogWarning("Carrier logo text image inspection could not run for {Document}, BOL {Bol}: {Message}", source.Name, index + 1, result.Content);
                continue;
            }

            var value = ParseValues(result.Content).FirstOrDefault(item => item.TemplateRowNumber == logoRow.RowNumber);
            var entityName = value?.EntityName?.Trim();
            var existingIndex = suggestions.FindIndex(item => item.BolIndex == index + 1 && item.TemplateRowNumber == logoRow.RowNumber);
            if (string.IsNullOrWhiteSpace(entityName))
            {
                var missing = new SuggestedScreeningRow(source.Index, logoRow.Heading, logoRow.RowNumber, null, null, source.Name, firstPage, 0m, "not-found", BolIndex: index + 1);
                if (existingIndex >= 0) suggestions[existingIndex] = missing; else suggestions.Add(missing);
                continue;
            }

            var entityType = NormalizeEntityType(value?.EntityTypeCode) ?? ScreeningProcessorService.InferEntityType(logoRow.Heading);
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Name*"] = entityName, ["Entity Type*"] = entityType };
            var found = new SuggestedScreeningRow(source.Index, logoRow.Heading, logoRow.RowNumber, entityName, entityType, source.Name,
                value?.SourcePageNumber is int reported && bolPages.Contains(reported) ? reported : firstPage,
                Math.Clamp(value?.Confidence ?? 0.7m, 0m, 1m), "needs-review", fields, index + 1);
            if (existingIndex >= 0) suggestions[existingIndex] = found; else suggestions.Add(found);
        }
    }

    private async Task<(IReadOnlyDictionary<int, VisionRowValue> Values, string? ConfigurationMessage)> ExtractSharedRowsFromImagesAsync(
        IReadOnlyCollection<TemplateRowDefinition> sharedRows, string sourceName, ProviderSettings settings,
        IReadOnlyList<PageImage> pages, CancellationToken cancellationToken)
    {
        var values = new Dictionary<int, VisionRowValue>();
        var directorCandidates = new List<VisionRowValue>();
        if (sharedRows.Count == 0) return (values, null);
        // Most client packs place remitter, proprietor and director details before the BOL
        // (typically pages 1–6). Include every shared heading in this one high-detail call.
        // We retain the full-document search below only for values still missing, so accuracy
        // is preserved without always sending all 30–40 pages to Claude a second time.
        var openingRows = sharedRows.ToArray();
        var openingPages = pages.Where(page => page.PageNumber <= SharedContextPageCount).ToArray();
        if (openingRows.Length > 0 && openingPages.Length > 0)
        {
            var result = await aiProviderService.AnalyzeImagesAsync(settings, settings.ScreeningProviderMode,
                BuildSharedPrompt(openingRows, sourceName, openingPages.Select(page => page.PageNumber), openingPages: true),
                openingPages.Select(page => page.Image).ToArray(), cancellationToken);
            if (result.RequiresConfiguration) return (values, result.Content);
            AddSharedValues(values, ParseValues(result.Content), openingRows, directorCandidates);
        }

        var requiredDirectorCount = sharedRows.Count(row => NormalizeHeading(row.Heading) == "DIRECTOR");
        var fullDocumentRows = sharedRows.Where(row => IsFullDocumentSharedHeading(row.Heading)
            && (NormalizeHeading(row.Heading) == "DIRECTOR"
                ? directorCandidates.Count < requiredDirectorCount
                : !values.ContainsKey(row.RowNumber)))
            .ToArray();
        var fullDocumentBatches = pages.OrderBy(page => page.PageNumber).Chunk(BolDetectionBatchSize).ToArray();
        foreach (var wave in fullDocumentBatches.Chunk(MaximumParallelClaudeRequests))
        {
            if (fullDocumentRows.Length == 0) break;
            var waveResults = await Task.WhenAll(wave.Select(async batch =>
            {
                var pageNumbers = batch.Select(page => page.PageNumber).ToArray();
                var result = await aiProviderService.AnalyzeImagesAsync(settings, settings.ScreeningProviderMode,
                    BuildSharedPrompt(fullDocumentRows, sourceName, pageNumbers),
                    batch.Select(page => page.Image).ToArray(), cancellationToken);
                return result;
            }));
            foreach (var result in waveResults)
            {
                if (result.RequiresConfiguration) return (values, result.Content);
                AddSharedValues(values, ParseValues(result.Content), fullDocumentRows, directorCandidates);
            }
        }
        AssignDirectorCandidates(values, sharedRows, directorCandidates);
        return (values, null);
    }

    private async Task<(IReadOnlyDictionary<int, VisionRowValue> Values, string? ConfigurationMessage)> ExtractSharedRowsFromTextAsync(
        IReadOnlyCollection<TemplateRowDefinition> sharedRows, string sourceName, ProviderSettings settings,
        SortedDictionary<int, string> pages, CancellationToken cancellationToken)
    {
        var values = new Dictionary<int, VisionRowValue>();
        var directorCandidates = new List<VisionRowValue>();
        if (sharedRows.Count == 0) return (values, null);
        var openingRows = sharedRows.Where(row => !IsFullDocumentSharedHeading(row.Heading)).ToArray();
        var openingPages = pages.Where(page => page.Key <= SharedContextPageCount).ToArray();
        if (openingRows.Length > 0 && openingPages.Length > 0)
        {
            var pageNumbers = openingPages.Select(page => page.Key).ToArray();
            var text = string.Join(Environment.NewLine, openingPages.Select(page => $"--- Page {page.Key} ---{Environment.NewLine}{page.Value}"));
            var result = await aiProviderService.AnalyzeAsync(settings, settings.ScreeningProviderMode,
                BuildSharedPrompt(openingRows, sourceName, pageNumbers, openingPages: true), text, cancellationToken);
            if (result.RequiresConfiguration) return (values, result.Content);
            AddSharedValues(values, ParseValues(result.Content), openingRows, directorCandidates);
        }

        var fullDocumentRows = sharedRows.Where(row => IsFullDocumentSharedHeading(row.Heading)).ToArray();
        foreach (var batch in pages.ToArray().Chunk(BolDetectionBatchSize))
        {
            if (fullDocumentRows.Length == 0) break;
            var pageNumbers = batch.Select(page => page.Key).ToArray();
            var text = string.Join(Environment.NewLine, batch.Select(page => $"--- Page {page.Key} ---{Environment.NewLine}{page.Value}"));
            var result = await aiProviderService.AnalyzeAsync(settings, settings.ScreeningProviderMode,
                BuildSharedPrompt(fullDocumentRows, sourceName, pageNumbers), text, cancellationToken);
            if (result.RequiresConfiguration) return (values, result.Content);
            AddSharedValues(values, ParseValues(result.Content), fullDocumentRows, directorCandidates);
        }
        AssignDirectorCandidates(values, sharedRows, directorCandidates);
        return (values, null);
    }

    private static void AddSharedValues(Dictionary<int, VisionRowValue> target, IReadOnlyCollection<VisionRowValue> found,
        IReadOnlyCollection<TemplateRowDefinition> requestedRows, ICollection<VisionRowValue> directorCandidates)
    {
        var rowsByNumber = requestedRows.ToDictionary(row => row.RowNumber);
        foreach (var value in found.Where(value => rowsByNumber.ContainsKey(value.TemplateRowNumber)
            && !string.IsNullOrWhiteSpace(value.EntityName)).OrderBy(value => value.TemplateRowNumber))
        {
            if (NormalizeHeading(rowsByNumber[value.TemplateRowNumber].Heading) == "DIRECTOR")
            {
                directorCandidates.Add(value);
                continue;
            }
            target.TryAdd(value.TemplateRowNumber, value);
        }
    }

    private static void AssignDirectorCandidates(Dictionary<int, VisionRowValue> values,
        IReadOnlyCollection<TemplateRowDefinition> sharedRows, IEnumerable<VisionRowValue> candidates)
    {
        var directorRows = sharedRows.Where(row => NormalizeHeading(row.Heading) == "DIRECTOR")
            .OrderBy(row => row.RowNumber).ToArray();
        var distinctCandidates = candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.EntityName))
            .GroupBy(candidate => NormalizeHeading(candidate.EntityName!))
            .Select(group => group.First())
            .ToArray();
        for (var index = 0; index < Math.Min(directorRows.Length, distinctCandidates.Length); index++)
            values[directorRows[index].RowNumber] = distinctCandidates[index];
    }

    private static IReadOnlyCollection<TemplateRowDefinition> GetSharedRows(IReadOnlyCollection<TemplateRowDefinition> rows) =>
        rows.Where(row => SharedHeadingNames.Contains(NormalizeHeading(row.Heading))).ToArray();

    private static string NormalizeHeading(string heading) => new(heading.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static bool IsFullDocumentSharedHeading(string heading) =>
        FullDocumentSharedHeadingNames.Contains(NormalizeHeading(heading));

    private static IReadOnlyCollection<SuggestedScreeningRow> ApplySharedRows(
        IReadOnlyCollection<SuggestedScreeningRow> suggestions, IReadOnlyCollection<TemplateRowDefinition> sharedRows,
        IReadOnlyDictionary<int, VisionRowValue> sharedValues, int sourceIndex, string sourceName, int bolCount)
    {
        if (sharedRows.Count == 0 || bolCount == 0) return suggestions;
        var sharedRowNumbers = sharedRows.Select(row => row.RowNumber).ToHashSet();
        var result = suggestions.Where(row => !sharedRowNumbers.Contains(row.TemplateRowNumber)).ToList();
        for (var bolIndex = 1; bolIndex <= bolCount; bolIndex++)
        foreach (var row in sharedRows)
        {
            sharedValues.TryGetValue(row.RowNumber, out var value);
            var name = value?.EntityName?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                result.Add(new SuggestedScreeningRow(sourceIndex, row.Heading, row.RowNumber, null, null, sourceName,
                    value?.SourcePageNumber, 0m, "not-found", BolIndex: bolIndex));
                continue;
            }
            var type = NormalizeEntityType(value?.EntityTypeCode) ?? ScreeningProcessorService.InferEntityType(row.Heading);
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Name*"] = name, ["Entity Type*"] = type };
            result.Add(new SuggestedScreeningRow(sourceIndex, row.Heading, row.RowNumber, name, type, sourceName,
                value?.SourcePageNumber, Math.Clamp(value?.Confidence ?? 0.7m, 0m, 1m), "needs-review", fields, bolIndex));
        }
        return result;
    }

    private async Task<(IReadOnlyList<IReadOnlyList<int>> Segments, string? ConfigurationMessage)> FindBolSegmentsFromTextAsync(
        ScreeningSource source,
        ProviderSettings settings,
        SortedDictionary<int, string> pages,
        CancellationToken cancellationToken)
    {
        var pageRoles = new Dictionary<int, string>();
        foreach (var batch in pages.ToArray().Chunk(BolDetectionBatchSize))
        {
            var pageNumbers = batch.Select(page => page.Key).ToArray();
            var text = string.Join(Environment.NewLine, batch.Select(page => $"--- Page {page.Key} ---{Environment.NewLine}{page.Value}"));
            var result = await aiProviderService.AnalyzeAsync(
                settings,
                settings.ScreeningProviderMode,
                BuildTextBolSplitPrompt(source.Name, pages.Count, pageNumbers),
                text,
                cancellationToken);
            if (result.RequiresConfiguration) return ([], result.Content);
            var labels = ParseBolPageLabels(result.Content, pageNumbers);
            if (labels is null)
                return ([], $"The BOL boundaries in pages {pageNumbers[0]}–{pageNumbers[^1]} could not be identified reliably. No partial extraction was saved.");
            foreach (var (pageNumber, role) in labels) pageRoles[pageNumber] = role;
        }

        var segments = GroupBolPages(pages.Keys, pageRoles);
        return segments.Count == 0
            ? ([], "No Bills of Lading were detected in this PDF. Confirm that it contains readable BOL pages and retry.")
            : (segments, null);
    }

    private static SortedDictionary<int, string> SplitTextPages(string text)
    {
        var matches = PageMarkerPattern.Matches(text);
        if (matches.Count == 0) return new SortedDictionary<int, string> { [1] = text };
        var pages = new SortedDictionary<int, string>();
        for (var index = 0; index < matches.Count; index++)
        {
            var match = matches[index];
            var start = match.Index + match.Length;
            var end = index + 1 < matches.Count ? matches[index + 1].Index : text.Length;
            if (int.TryParse(match.Groups["page"].Value, out var number)) pages[number] = text[start..end].Trim();
        }
        return pages;
    }

    private async Task<(IReadOnlyList<IReadOnlyList<int>> Segments, string? ConfigurationMessage)> FindBolsAsync(
        ScannedScreeningSource source,
        ProviderSettings settings,
        IReadOnlyList<PageImage> pages,
        CancellationToken cancellationToken)
    {
        try
        {
            var pageRoles = new Dictionary<int, string>();
            var batches = pages.Chunk(BolDetectionBatchSize).ToArray();
            foreach (var wave in batches.Chunk(MaximumParallelClaudeRequests))
            {
                var waveResults = await Task.WhenAll(wave.Select(async batch =>
                {
                    var pageNumbers = batch.Select(page => page.PageNumber).ToArray();
                    var result = await aiProviderService.AnalyzeImagesAsync(
                        settings,
                        settings.ScreeningProviderMode,
                        BuildBolSplitPrompt(source.Name, pages.Count, pageNumbers),
                        batch.Select(page => page.Image with { LowDetail = true }).ToArray(),
                        cancellationToken);
                    return (pageNumbers, result);
                }));
                foreach (var (pageNumbers, result) in waveResults)
                {
                    if (result.RequiresConfiguration) return ([], result.Content);
                    var labels = ParseBolPageLabels(result.Content, pageNumbers);
                    if (labels is null)
                        return ([], $"The BOL boundaries in pages {pageNumbers[0]}–{pageNumbers[^1]} could not be identified reliably. No partial extraction was saved.");
                    foreach (var (pageNumber, role) in labels) pageRoles[pageNumber] = role;
                }
            }

            var segments = GroupBolPages(pages.Select(page => page.PageNumber), pageRoles);
            return segments.Count == 0
                ? ([], "No Bills of Lading were detected in this PDF. Confirm that it contains readable BOL pages and retry.")
                : (segments, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "BOL splitting failed for {Document}", source.Name);
            return ([], "The scanned PDF could not be segmented into BOLs. Check the AI provider settings and retry.");
        }
    }

    private static IReadOnlyList<IReadOnlyList<int>> GroupBolPages(IEnumerable<int> pageNumbers, IReadOnlyDictionary<int, string> pageRoles)
    {
        var segments = new List<List<int>>();
        List<int>? current = null;
        foreach (var pageNumber in pageNumbers)
        {
            var role = pageRoles.GetValueOrDefault(pageNumber, "other");
            if (role == "start")
            {
                current = [];
                segments.Add(current);
                current.Add(pageNumber);
            }
            else if (role == "continuation" && current is not null)
            {
                current.Add(pageNumber);
            }
            else if (role == "other")
            {
                current = null;
            }
        }
        return segments.Select(segment => (IReadOnlyList<int>)segment).ToArray();
    }

    private async Task<VisionScreeningOutcome> ExtractBolAsync(
        IReadOnlyCollection<TemplateRowDefinition> templateRows,
        ScannedScreeningSource source,
        ProviderSettings settings,
        IReadOnlyList<PageImage> bolPages,
        int bolIndex,
        CancellationToken cancellationToken)
    {
        var images = bolPages.Select(page => page.Image).ToArray();
        var pageNumbers = bolPages.Select(page => page.PageNumber).ToArray();
        var values = new List<VisionRowValue>();
        foreach (var rowBatch in templateRows.Chunk(ExtractionFieldBatchSize))
        {
            var result = await aiProviderService.AnalyzeImagesAsync(
                settings,
                settings.ScreeningProviderMode,
                BuildPrompt(rowBatch, [source.Name], pageNumbers),
                images,
                cancellationToken);
            if (result.RequiresConfiguration)
            {
                logger.LogWarning("Vision extraction was not available: {Reason}", result.Content);
                return new VisionScreeningOutcome([], result.Content);
            }

            var parsed = ParseValues(result.Content);
            if (parsed.Count == 0)
            {
                logger.LogWarning("Vision extraction returned no valid JSON rows for BOL {Bol} of {Document}, headings: {Headings}. Response prefix: {Response}", bolIndex, source.Name, string.Join(", ", rowBatch.Select(row => row.Heading)), result.Content[..Math.Min(result.Content.Length, 300)]);
                continue;
            }
            values.AddRange(parsed);
        }

        if (values.Count == 0)
        {
            return new VisionScreeningOutcome([], "The AI completed but returned no valid extracted fields. Verify that the selected model supports document vision and retry.");
        }

        var suggestions = templateRows.Select(templateRow =>
        {
            var value = values.FirstOrDefault(item => item.TemplateRowNumber == templateRow.RowNumber);
            var entityName = value?.EntityName?.Trim();
            if (value is null || string.IsNullOrWhiteSpace(entityName))
            {
                return new SuggestedScreeningRow(source.Index, templateRow.Heading, templateRow.RowNumber, null, null, source.Name, null, 0m, "not-found", null, bolIndex);
            }

            var entityType = NormalizeEntityType(value.EntityTypeCode) ?? ScreeningProcessorService.InferEntityType(templateRow.Heading);
            int? pageNumber = value.SourcePageNumber is int reported && pageNumbers.Contains(reported) ? reported : null;
            var fields = CreateFields(entityName, entityType, value.Fields);
            return new SuggestedScreeningRow(
                source.Index,
                templateRow.Heading,
                templateRow.RowNumber,
                entityName,
                entityType,
                source.Name,
                pageNumber,
                Math.Clamp(value.Confidence ?? 0.7m, 0m, 1m),
                "needs-review",
                fields,
                bolIndex);
        }).ToList();
        var stampValues = await ExtractStampBlockFieldsAsync(templateRows, source, settings, bolPages, bolIndex, cancellationToken);
        foreach (var stampValue in stampValues)
        {
            var existingIndex = suggestions.FindIndex(item => item.TemplateRowNumber == stampValue.TemplateRowNumber);
            if (existingIndex >= 0) suggestions[existingIndex] = stampValue;
        }
        return new VisionScreeningOutcome(suggestions, null);
    }

    private async Task<IReadOnlyCollection<SuggestedScreeningRow>> ExtractStampBlockFieldsAsync(
        IReadOnlyCollection<TemplateRowDefinition> templateRows, ScannedScreeningSource source, ProviderSettings settings,
        IReadOnlyList<PageImage> bolPages, int bolIndex, CancellationToken cancellationToken)
    {
        var requestedRows = templateRows.Where(row => StampBlockHeadingNames.Contains(NormalizeHeading(row.Heading))).ToArray();
        if (requestedRows.Length == 0 || bolPages.Count == 0) return [];

        // The signature/stamp is normally on the first BOL page. Sending only that image keeps this focused call low-cost.
        var page = bolPages[0];
        var result = await aiProviderService.AnalyzeImagesAsync(settings, settings.ScreeningProviderMode,
            BuildStampBlockPrompt(requestedRows, source.Name, bolIndex, page.PageNumber), [page.Image], cancellationToken);
        if (result.RequiresConfiguration)
        {
            logger.LogWarning("Stamp block extraction could not run for {Document}, BOL {Bol}: {Reason}", source.Name, bolIndex, result.Content);
            return [];
        }

        var values = ParseValues(result.Content)
            .Where(value => requestedRows.Any(row => row.RowNumber == value.TemplateRowNumber))
            .GroupBy(value => value.TemplateRowNumber)
            .Select(group => group.First())
            .ToArray();
        return values.Where(value => !string.IsNullOrWhiteSpace(value.EntityName)).Select(value =>
        {
            var row = requestedRows.First(item => item.RowNumber == value.TemplateRowNumber);
            var name = value.EntityName!.Trim();
            var type = NormalizeEntityType(value.EntityTypeCode) ?? ScreeningProcessorService.InferEntityType(row.Heading);
            return new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, name, type, source.Name, page.PageNumber,
                Math.Clamp(value.Confidence ?? 0.7m, 0m, 1m), "needs-review", CreateFields(name, type, value.Fields), bolIndex);
        }).ToArray();
    }

    private async Task<(IReadOnlyList<PageImage> Pages, string? ConfigurationMessage)> ExtractPageImages(IReadOnlyCollection<ScannedScreeningSource> sources, CancellationToken cancellationToken, int dpi = FieldExtractionRenderDpi)
    {
        var images = new List<PageImage>();
        var totalBytes = 0;
        foreach (var source in sources)
        {
            int pageCount;
            using (var document = PdfDocument.Open(source.StoragePath))
            {
                pageCount = document.NumberOfPages;
                if (document.NumberOfPages > MaximumPages)
                    return ([], $"{source.Name} has {document.NumberOfPages} pages. Scanned BOL extraction currently supports up to {MaximumPages} pages per PDF.");
            }

            var renderedPages = await RenderPdfPagesAsync(source, cancellationToken, dpi);
            if (renderedPages.Count != pageCount || !renderedPages.Select(page => page.PageNumber).Order().SequenceEqual(Enumerable.Range(1, pageCount)))
                return ([], $"{source.Name} could not be rendered completely. Install Poppler and retry; no partial result was saved.");
            foreach (var page in renderedPages)
            {
                if (images.Count >= MaximumPages || totalBytes + page.Bytes.Length > MaximumImageBytes)
                    return ([], $"{source.Name} exceeds the scanned-image processing limit. Reduce its resolution or split the PDF, then retry.");
                totalBytes += page.Bytes.Length;
                images.Add(new PageImage(page.PageNumber, new AiImage(source.Name, page.PageNumber, page.MediaType, Convert.ToBase64String(page.Bytes))));
            }
        }
        return (images, null);
    }

    private async Task<IReadOnlyCollection<RenderedPdfPage>> RenderPdfPagesAsync(ScannedScreeningSource source, CancellationToken cancellationToken, int dpi)
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), $"summary-studio-ocr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);
        try
        {
            var prefix = Path.Combine(workingDirectory, "page");
            var command = ResolvePdfToImageCommand();
            var startInfo = new ProcessStartInfo
            {
                FileName = command,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-jpeg");
            startInfo.ArgumentList.Add("-r");
            startInfo.ArgumentList.Add(dpi.ToString());
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("-l");
            startInfo.ArgumentList.Add(MaximumPages.ToString());
            startInfo.ArgumentList.Add(source.StoragePath);
            startInfo.ArgumentList.Add(prefix);
            using var process = Process.Start(startInfo);
            if (process is null) return [];
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0)
            {
                var error = await process.StandardError.ReadToEndAsync(cancellationToken);
                logger.LogWarning("PDF-to-image conversion failed for {Document}: {Error}", source.Name, error);
                return ExtractEmbeddedPdfImages(source, cancellationToken);
            }

            return Directory.GetFiles(workingDirectory, "page-*.jpg")
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select((path, index) => new RenderedPdfPage(index + 1, "image/jpeg", File.ReadAllBytes(path)))
                .Where(page => page.Bytes.Length > 0)
                .ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PDF-to-image conversion was unavailable for {Document}", source.Name);
            return ExtractEmbeddedPdfImages(source, cancellationToken);
        }
        finally
        {
            if (Directory.Exists(workingDirectory)) Directory.Delete(workingDirectory, recursive: true);
        }
    }

    private static IReadOnlyCollection<RenderedPdfPage> ExtractEmbeddedPdfImages(ScannedScreeningSource source, CancellationToken cancellationToken)
    {
        using var document = PdfDocument.Open(source.StoragePath);
        return document.GetPages()
            .Take(MaximumPages)
            .Select(page =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var image = page.GetImages().OrderByDescending(item => (long)item.WidthInSamples * item.HeightInSamples).FirstOrDefault();
                return image is not null && image.TryGetPng(out var pngBytes) && pngBytes.Length > 0
                    ? new RenderedPdfPage(page.Number, "image/png", pngBytes)
                    : null;
            })
            .Where(page => page is not null)
            .Select(page => page!)
            .ToArray();
    }

    private string ResolvePdfToImageCommand()
    {
        var configured = configuration["Ocr:PdfToImageCommand"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured)) return configured;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "poppler", "pdftoppm.exe"),
            Path.Combine(AppContext.BaseDirectory, "pdftoppm.exe"),
            Path.Combine(userProfile, ".cache", "codex-runtimes", "codex-primary-runtime", "dependencies", "native", "poppler", "Library", "bin", "pdftoppm.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "poppler", "Library", "bin", "pdftoppm.exe")
        };
        return candidates.FirstOrDefault(File.Exists) ?? "pdftoppm";
    }

    private static string BuildBolSplitPrompt(string sourceName, int pageCount, IReadOnlyCollection<int> pageNumbers) =>
        string.Join(Environment.NewLine,
        [
            $"These images are selected pages from the full {pageCount}-page scanned PDF named {sourceName}. Their PDF page numbers, in image order, are {string.Join(", ", pageNumbers)}.",
            "The PDF can contain unrelated paperwork and multiple separate Bills of Lading (BOLs). Each BOL can span several pages.",
            "Classify every supplied page as exactly one of: start (first page of a new BOL), continuation (another page of the current BOL), or other (not part of any BOL). Do not treat the whole PDF as one BOL.",
            "A continuation page is not a new BOL even if it repeats the BOL title. Use a new BOL number, a new first-page layout, and document boundaries to distinguish separate BOLs. Pages containing invoices, tax forms, certificates, or unrelated company documents are other.",
            "Return JSON only, in this exact shape, with one entry for every supplied page and its actual PDF page number:",
            "{\"pages\":[{\"pageNumber\":7,\"role\":\"start\"},{\"pageNumber\":8,\"role\":\"continuation\"},{\"pageNumber\":9,\"role\":\"start\"},{\"pageNumber\":10,\"role\":\"other\"}]}",
            "Rules:",
            "- Use only the supplied images; never invent missing page numbers.",
            "- Pages are only a small batch from a larger file; the first supplied page may be a continuation or unrelated. Do not call it a start just because it appears first in this batch.",
            "- Return all BOLs visible in the batch, not only the first one."
        ]);

    private static string BuildSinglePageBolPrompt(IReadOnlyCollection<TemplateRowDefinition> rows, string sourceName, int pageNumber) =>
        string.Join(Environment.NewLine,
        [
            $"The image is page {pageNumber} of {sourceName}. It may contain one or several separate Bills of Lading (BOLs).",
            "Extract each BOL separately in visual reading order. For every BOL, return the visible value for each requested template heading. Do not combine values across BOLs or invent missing values.",
            "For SHIPPER'S COUNTRY, read the country from the shipper's address when it is shown there, and return only the country name.",
            CarrierNameInstruction,
            "For SIGNATURE, return the printed individual name in the BOL signature section, especially the name after wording such as 'AS AGENT FOR CAPT'. Do not return a company stamp, the words 'AS AGENT', or an unreadable handwritten signature. Include the printed title 'CAPT' when it appears with the person's name.",
            "For CARRIER LOGO TEXT, read the exact brand/name printed in the logo or masthead at the top of this BOL page, including stylized text. This is a separate field from CARRIER NAME and VESSEL; do not substitute a vessel name.",
            "Return JSON only in this shape:",
            "{\"rows\":[{\"bolIndex\":1,\"templateRowNumber\":2,\"entityName\":\"exact visible name\",\"entityTypeCode\":\"O\",\"sourcePageNumber\":1,\"confidence\":0.95}]}",
            "Use bolIndex 1, 2, 3... in the order the BOLs appear. Repeat each templateRowNumber for every BOL where the heading is visible.",
            "Requested template headings:",
            string.Join(Environment.NewLine, rows.GroupBy(row => row.Heading, StringComparer.OrdinalIgnoreCase).SelectMany(group => group.Select((row, index) => $"- templateRowNumber {row.RowNumber}: {row.Heading} (occurrence {index + 1})")))
        ]);

    private static string BuildPrompt(IReadOnlyCollection<TemplateRowDefinition> rows, IEnumerable<string> sourceNames, IReadOnlyCollection<int> pageNumbers) =>
        string.Join(Environment.NewLine,
        [
            "Extract exactly one visible entity name for each requested heading from the scanned source documents. Each image belongs to a source file and page. Do not include addresses, identifiers, or other details in the name.",
            string.Empty,
            $"Source files: {string.Join(", ", sourceNames)}",
            $"The images are PDF pages {string.Join(", ", pageNumbers)}, in that order. Together they are one single Bill of Lading. Report sourcePageNumber as the PDF page number from this list.",
            string.Empty,
            "Return JSON only, with this exact shape:",
            "{\"rows\":[{\"templateRowNumber\":2,\"entityName\":\"exact visible name\",\"entityTypeCode\":\"O\",\"fields\":{\"Alternate Name(s)\":\"visible former or alias name\",\"Country Location\":\"visible country\"},\"sourceFileName\":\"source.pdf\",\"sourcePageNumber\":1,\"confidence\":0.95}]}",
            string.Empty,
            "Type codes: I = individual, O = organisation, V = vessel, U = location or country.",
            "Rules:",
            "- Return at most one object for each requested template row number.",
            "- Return one object for every requested row where the entity name is visible.",
            "- Use entityName for the requested heading. In optional fields, return additional visible values only when their exact output-column header is known, such as Alternate Name(s), Country Location, Place of Birth, Citizenship, Registered Country, or Identification Number(s). Preserve all explicitly printed former names/aliases in Alternate Name(s), separated by semicolons. Do not put unrelated parties into another entity's fields.",
            "- For SHIPPER'S COUNTRY, extract the country shown in the shipper's address and return only the country name, not the full address.",
            $"- {CarrierNameInstruction}",
            "- For SIGNATURE, return the printed person's name in the BOL signature section, such as the name after 'AS AGENT FOR CAPT'. Include the printed 'CAPT' title when present. Do not return a company stamp, 'AS AGENT', or a handwritten mark as the value.",
            "- For CARRIER LOGO TEXT, extract the exact brand/name printed in the logo or masthead at the top of this BOL page image. It is separate from CARRIER NAME and VESSEL.",
            "- Never use information outside the scanned images.",
            string.Empty,
            "Requested template rows:",
            string.Join(Environment.NewLine, rows.GroupBy(row => row.Heading, StringComparer.OrdinalIgnoreCase).SelectMany(group => group.Select((row, index) => $"- {row.RowNumber}: {row.Heading} (occurrence {index + 1})")))
        ]);

    private static string BuildTextBolSplitPrompt(string sourceName, int pageCount, IReadOnlyCollection<int> pageNumbers) =>
        string.Join(Environment.NewLine,
        [
            $"These are text sections from selected pages of the full {pageCount}-page PDF named {sourceName}. Their PDF page numbers are {string.Join(", ", pageNumbers)}.",
            "The PDF may contain unrelated paperwork and multiple separate Bills of Lading (BOLs). A BOL may span multiple pages.",
            "Classify each supplied page as exactly one of: start (first page of a new BOL), continuation (another page of the current BOL), or other (not part of a BOL).",
            "Use BOL numbers, BOL titles, shipping fields, page-number markers, and document boundaries. Do not call a page a new BOL only because a batch starts there. Exclude invoices and unrelated paperwork.",
            "Return JSON only, with one entry for each supplied page and its actual PDF page number:",
            "{\"pages\":[{\"pageNumber\":7,\"role\":\"start\"},{\"pageNumber\":8,\"role\":\"continuation\"},{\"pageNumber\":9,\"role\":\"other\"}]}"
        ]);

    private static string BuildTextPrompt(IReadOnlyCollection<TemplateRowDefinition> rows, string sourceName, int bolIndex, IReadOnlyCollection<int> pageNumbers) =>
        string.Join(Environment.NewLine,
        [
            $"Extract entities only from BOL {bolIndex} in the PDF named {sourceName}. The supplied text contains only pages {string.Join(", ", pageNumbers)} already identified as belonging to this one BOL.",
            "One BOL may span multiple pages. Extract the visible value for each requested template heading from this BOL only. Do not search for or combine another BOL, and do not invent missing values.",
            "Return JSON only in this exact shape:",
            "{\"rows\":[{\"templateRowNumber\":2,\"entityName\":\"exact visible name\",\"entityTypeCode\":\"O\",\"fields\":{\"Alternate Name(s)\":\"visible former or alias name\",\"Country Location\":\"visible country\"},\"sourcePageNumber\":7,\"confidence\":0.95}]}",
            "Return at most one object per requested template row. sourcePageNumber must be a page from the supplied list.",
            "Return the requested entity in entityName. Put an explicitly printed former/alias name in fields.Alternate Name(s), and a visible country/location in its matching fields key when present; do not combine unrelated parties or full addresses into entityName.",
            "For SHIPPER'S COUNTRY, extract the country named in the shipper's address and return only the country name.",
            CarrierNameInstruction,
            "For SIGNATURE, use the printed person's name in the BOL signature section, especially after 'AS AGENT FOR CAPT'. Include 'CAPT' if printed. Exclude company stamps, 'AS AGENT', and handwritten marks.",
            "Requested template headings:",
            string.Join(Environment.NewLine, rows.Select(row => $"- templateRowNumber {row.RowNumber}: {row.Heading}"))
        ]);

    private static string BuildCarrierLogoTextPrompt(TemplateRowDefinition row, string sourceName, int bolIndex, int pageNumber) =>
        string.Join(Environment.NewLine,
        [
            $"Inspect the image of page {pageNumber} from {sourceName}. It is the first page of BOL {bolIndex}.",
            "Read the exact brand/name printed as a logo or masthead at the top of this BOL page, including text embedded in a graphic. Do not return the vessel, voyage, shipper, consignee, or a different carrier field. This value belongs only to this BOL.",
            $"Return JSON only: {{\"rows\":[{{\"templateRowNumber\":{row.RowNumber},\"entityName\":\"exact visible logo text\",\"entityTypeCode\":\"O\",\"sourcePageNumber\":{pageNumber},\"confidence\":0.95}}]}}. If unreadable, return an empty entityName."
        ]);

    private static string BuildStampBlockPrompt(IReadOnlyCollection<TemplateRowDefinition> rows, string sourceName, int bolIndex, int pageNumber) =>
        string.Join(Environment.NewLine,
        [
            $"Inspect only the lower-right signature, stamp, and agency area of page {pageNumber} from BOL {bolIndex} in {sourceName}.",
            "Extract each requested value exactly as printed. Keep the legal carrier, carrier agent/stamp organisation, and printed signatory distinct. A company following 'by agent', 'as agent', 'for', or shown in a stamp is an agent/stamp organisation, not CARRIER NAME. A handwritten mark alone is not a signatory name.",
            "Return JSON only:",
            "{\"rows\":[{\"templateRowNumber\":2,\"entityName\":\"exact visible name\",\"entityTypeCode\":\"O\",\"sourcePageNumber\":7,\"confidence\":0.95}]}",
            "Requested template rows:",
            string.Join(Environment.NewLine, rows.Select(row => $"- templateRowNumber {row.RowNumber}: {row.Heading}"))
        ]);

    private static string BuildSharedPrompt(IReadOnlyCollection<TemplateRowDefinition> rows, string sourceName, IEnumerable<int> pageNumbers, bool openingPages = false) =>
        string.Join(Environment.NewLine,
        [
            openingPages
                ? $"These are the opening pages ({string.Join(", ", pageNumbers)}) of the full PDF {sourceName}, where the remittance and shared company details appear."
                : $"These are pages ({string.Join(", ", pageNumbers)}) from the full PDF {sourceName}; search for shared company details that may appear after a BOL.",
            "Extract the value for each requested shared heading only if it is visibly present on the supplied pages. These values apply to every BOL in this PDF.",
            "Return one row per requested templateRowNumber. Preserve duplicate rows. For multiple DIRECTOR rows, return distinct director names in order of appearance, one per row; do not repeat a person just because the name appears on several pages. If a value is not present on these pages, return null. Do not infer or invent values.",
            "For LOCAL INVOICE BILL TO, use the company name shown in the invoice's To or Bill To section, even when the invoice does not print the words 'Local Invoice Bill To'. Return only the company name.",
            "Return JSON only in this shape:",
            "{\"rows\":[{\"templateRowNumber\":2,\"entityName\":\"exact visible name\",\"entityTypeCode\":\"O\",\"sourcePageNumber\":1,\"confidence\":0.95}]}",
            "Return only the requested names, not addresses or other details. Type codes: I = individual, O = organisation, V = vessel, U = location or country.",
            "Requested shared headings:",
            string.Join(Environment.NewLine, rows.Select(row => $"- templateRowNumber {row.RowNumber}: {row.Heading}"))
        ]);

    private static string? NormalizeEntityType(string? value)
    {
        var code = value?.Trim().ToUpperInvariant();
        return code is "I" or "O" or "V" or "U" ? code : null;
    }

    private static Dictionary<string, string> CreateFields(string name, string type, IReadOnlyDictionary<string, string>? additional)
    {
        var fields = additional is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(additional, StringComparer.OrdinalIgnoreCase);
        fields["Name*"] = name;
        fields["Entity Type*"] = type;
        return fields;
    }

    private static string? ExtractJsonObject(string response)
    {
        var json = response.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            json = json[(json.IndexOf('\n') + 1)..];
            var closingFence = json.LastIndexOf("```", StringComparison.Ordinal);
            if (closingFence >= 0) json = json[..closingFence];
        }
        var first = json.IndexOf('{');
        var last = json.LastIndexOf('}');
        return first < 0 || last <= first ? null : json[first..(last + 1)];
    }

    private static Dictionary<int, string>? ParseBolPageLabels(string response, IReadOnlyCollection<int> expectedPages)
    {
        var json = ExtractJsonObject(response);
        if (json is null) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<BolPageLabelResponse>(json, JsonOptions);
            var labels = payload?.Pages?
                .Where(page => expectedPages.Contains(page.PageNumber) && page.Role is not null)
                .GroupBy(page => page.PageNumber)
                .ToDictionary(group => group.Key, group => group.First().Role!.Trim().ToLowerInvariant());
            if (labels is null || labels.Count != expectedPages.Count || labels.Values.Any(role => role is not ("start" or "continuation" or "other"))) return null;
            return labels;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyCollection<VisionRowValue> ParseValues(string response)
    {
        var json = ExtractJsonObject(response);
        if (json is null) return [];

        try
        {
            var payload = JsonSerializer.Deserialize<VisionResponse>(json, JsonOptions);
            return payload?.Rows?.Where(row => row.TemplateRowNumber > 0).ToArray() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class VisionResponse
    {
        public IReadOnlyCollection<VisionRowValue>? Rows { get; init; }
    }

    private sealed class VisionRowValue
    {
        public int BolIndex { get; init; } = 1;
        public int TemplateRowNumber { get; init; }
        public string? EntityName { get; init; }
        public Dictionary<string, string>? Fields { get; init; }
        public string? EntityTypeCode { get; init; }
        public string? SourceFileName { get; init; }
        public int? SourcePageNumber { get; init; }
        public decimal? Confidence { get; init; }
    }

    private sealed class BolPageLabelResponse
    {
        public IReadOnlyCollection<BolPageLabel>? Pages { get; init; }
    }

    private sealed class BolPageLabel
    {
        public int PageNumber { get; init; }
        public string? Role { get; init; }
    }

    private sealed record PageImage(int PageNumber, AiImage Image);
    private sealed record RenderedPdfPage(int PageNumber, string MediaType, byte[] Bytes);
}
