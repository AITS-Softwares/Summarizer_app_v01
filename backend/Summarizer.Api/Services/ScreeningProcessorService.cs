using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Summarizer.Api.Models;

namespace Summarizer.Api.Services;

public sealed record TemplateRowDefinition(int RowNumber, string Heading);
public sealed record TemplateDefinition(string WorksheetName, int HeaderRowNumber, IReadOnlyCollection<TemplateRowDefinition> Rows, IReadOnlyDictionary<string, int> Columns);
public sealed record ScreeningSource(int Index, string Name, string? Text, string Status);
public sealed record SuggestedScreeningRow(int SourceFileIndex, string Heading, int TemplateRowNumber, string? EntityName, string? EntityTypeCode, string? SourceFileName, int? SourcePageNumber, decimal Confidence, string Status, IReadOnlyDictionary<string, string>? Fields = null, int BolIndex = 1);

public sealed class ScreeningProcessorService
{
    private static readonly HashSet<string> SharedExportHeadings = new(StringComparer.Ordinal)
    {
        "remittersname", "beneficiarysname", "director", "localinvoicebillto",
        "nameoftheproprietorshipfirm", "nameofsignatoryca"
    };
    public TemplateDefinition ReadTemplate(Stream stream)
    {
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheets.FirstOrDefault() ?? throw new InvalidDataException("The workbook has no worksheet.");
        var headerRow = FindHeaderRow(sheet);
        var headingColumn = FindColumn(sheet, headerRow, "heading");
        if (headingColumn == 0 || FindColumn(sheet, headerRow, "name") == 0 || FindColumn(sheet, headerRow, "entitytype") == 0)
        {
            throw new InvalidDataException("The template needs Heading, Name*, and Entity Type* columns.");
        }

        var rows = sheet.RowsUsed()
            .Where(row => row.RowNumber() > headerRow)
            .Select(row => new TemplateRowDefinition(row.RowNumber(), row.Cell(headingColumn).GetString().Trim()))
            .Where(row => !string.IsNullOrWhiteSpace(row.Heading))
            .ToArray();
        if (rows.Length == 0) throw new InvalidDataException("The template has no headings below its header row.");

        var columns = sheet.Row(headerRow).CellsUsed().ToDictionary(cell => cell.GetString().Trim(), cell => cell.Address.ColumnNumber, StringComparer.OrdinalIgnoreCase);
        return new TemplateDefinition(sheet.Name, headerRow, rows, columns);
    }

    public IReadOnlyCollection<SuggestedScreeningRow> SuggestRows(
        IReadOnlyCollection<TemplateRowDefinition> templateRows,
        IReadOnlyCollection<ScreeningSource> sources)
    {
        return sources.SelectMany(source => templateRows.Select(row => SuggestRow(row, source))).ToArray();
    }

    public string ExportCompletedTemplate(ScreeningTemplate template, IReadOnlyCollection<ScreeningRow> rows, string outputDirectory, string templateFilePath)
    {
        Directory.CreateDirectory(outputDirectory);
        using var workbook = new XLWorkbook(templateFilePath);
        var sheet = workbook.Worksheet(template.WorksheetName);
        var headingColumn = FindColumn(sheet, template.HeaderRowNumber, "heading");

        var templateRows = DeserializeRows(template.RowsJson).OrderBy(row => row.RowNumber).ToArray();
        // The stored rows retain every BOL and heading for evidence. The client-facing workbook
        // consolidates document-wide headings, while keeping BOL-specific rows in their original order.
        // This happens only during export: no extraction request, prompt, timing, or model usage changes.
        var consolidatedRows = ConsolidateForExport(rows);
        var firstOutputRow = template.HeaderRowNumber + 1;
        var sourceLastRow = templateRows.Length == 0 ? firstOutputRow : templateRows.Max(row => row.RowNumber);
        var outputLastRow = firstOutputRow + Math.Max(consolidatedRows.Count, 1) - 1;
        if (outputLastRow > sourceLastRow)
        {
            for (var rowNumber = sourceLastRow + 1; rowNumber <= outputLastRow; rowNumber++)
                sheet.Row(sourceLastRow).CopyTo(sheet.Row(rowNumber));
        }
        for (var rowNumber = firstOutputRow; rowNumber <= Math.Max(sourceLastRow, outputLastRow); rowNumber++)
            foreach (var cell in sheet.Row(rowNumber).CellsUsed())
                cell.Clear(XLClearOptions.Contents);

        for (var recordIndex = 0; recordIndex < consolidatedRows.Count; recordIndex++)
        {
            var (row, fields) = consolidatedRows[recordIndex];
            var outputRowNumber = firstOutputRow + recordIndex;
            foreach (var cell in sheet.Row(template.HeaderRowNumber).CellsUsed())
            {
                var header = cell.GetString().Trim();
                if (header.Equals("Heading", StringComparison.OrdinalIgnoreCase)) continue;
                if (fields.TryGetValue(header, out var value)) sheet.Cell(outputRowNumber, cell.Address.ColumnNumber).Value = value;
            }
        }
        if (headingColumn > 0) sheet.Column(headingColumn).Delete();

        var evidence = workbook.Worksheets.Add("Processing Evidence");
        evidence.Cell(1, 1).Value = "Source file";
        evidence.Cell(1, 2).Value = "BOL number";
        evidence.Cell(1, 3).Value = "Template row";
        evidence.Cell(1, 4).Value = "Heading";
        evidence.Cell(1, 5).Value = "Source page";
        evidence.Cell(1, 6).Value = "Confidence";
        evidence.Cell(1, 7).Value = "Status";
        evidence.Cell(1, 8).Value = "Extracted name";
        foreach (var header in evidence.Row(1).CellsUsed()) header.Style.Font.Bold = true;
        var evidenceRow = 2;
        foreach (var row in rows.OrderBy(row => row.SourceFileIndex).ThenBy(row => row.BolIndex).ThenBy(row => row.TemplateRowNumber))
        {
            evidence.Cell(evidenceRow, 1).Value = row.SourceFileName ?? string.Empty;
            evidence.Cell(evidenceRow, 2).Value = row.BolIndex;
            evidence.Cell(evidenceRow, 3).Value = row.TemplateRowNumber;
            evidence.Cell(evidenceRow, 4).Value = row.Heading;
            evidence.Cell(evidenceRow, 5).Value = row.SourcePageNumber;
            evidence.Cell(evidenceRow, 6).Value = row.Confidence;
            evidence.Cell(evidenceRow, 7).Value = row.Status;
            evidence.Cell(evidenceRow, 8).Value = row.EntityName ?? string.Empty;
            evidenceRow++;
        }
        evidence.Columns().AdjustToContents();

        var outputPath = Path.Combine(outputDirectory, $"screening-result-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.xlsx");
        workbook.SaveAs(outputPath);
        return outputPath;
    }

    private static List<(ScreeningRow Row, Dictionary<string, string> Fields)> ConsolidateForExport(IReadOnlyCollection<ScreeningRow> rows)
    {
        var result = new List<(ScreeningRow, Dictionary<string, string>)>();
        var seenSharedValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.OrderBy(row => row.SourceFileIndex).ThenBy(row => row.BolIndex).ThenBy(row => row.TemplateRowNumber))
        {
            var name = row.EntityName?.Trim();
            if (string.IsNullOrWhiteSpace(name) || IsExportPlaceholder(name)) continue;
            var normalizedHeading = NormalizeHeader(row.Heading);
            var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(row.ExtractedFieldsJson) ?? [];
            fields = new Dictionary<string, string>(fields, StringComparer.OrdinalIgnoreCase);
            fields["Name*"] = name;
            if (!string.IsNullOrWhiteSpace(row.EntityTypeCode)) fields["Entity Type*"] = row.EntityTypeCode;

            if (SharedExportHeadings.Contains(normalizedHeading))
            {
                var key = $"{normalizedHeading}|{NormalizeExportValue(name)}|{row.EntityTypeCode}";
                if (!seenSharedValues.Add(key)) continue;
            }
            result.Add((row, fields));
        }
        return result;
    }

    private static bool IsExportPlaceholder(string value)
    {
        var normalized = NormalizeExportValue(value);
        return normalized is "ASAGENT" or "CAPT"
            || normalized.StartsWith("HANDWRITTENMARKONLY", StringComparison.Ordinal);
    }

    private static string NormalizeExportValue(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static IReadOnlyCollection<TemplateRowDefinition> DeserializeRows(string rowsJson) =>
        JsonSerializer.Deserialize<List<TemplateRowDefinition>>(rowsJson) ?? [];

    public static string SerializeRows(IReadOnlyCollection<TemplateRowDefinition> rows) => JsonSerializer.Serialize(rows);

    private static SuggestedScreeningRow SuggestRow(TemplateRowDefinition row, ScreeningSource source)
    {
        if (!string.IsNullOrWhiteSpace(source.Text))
        {
            var value = ExtractValueAfterHeading(source.Text!, row.Heading);
            if (!string.IsNullOrWhiteSpace(value))
            {
                var entityType = InferEntityType(row.Heading);
                return new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, value, entityType, source.Name, FindPageNumber(source.Text!, row.Heading), 0.55m, "needs-review", new Dictionary<string, string> { ["Name*"] = value, ["Entity Type*"] = entityType });
            }
        }

        return new SuggestedScreeningRow(source.Index, row.Heading, row.RowNumber, null, null, source.Name, null, 0m, source.Status == "ocr-required" ? "ocr-required" : "not-found");
    }

    private static string? ExtractValueAfterHeading(string text, string heading)
    {
        var headingPattern = string.Join("\\s+", Regex.Split(heading.Trim(), "\\s+").Select(Regex.Escape));
        var match = Regex.Match(text, $"{headingPattern}\\s*[:\\-]?\\s*(?<value>[^\\r\\n]{{2,160}})", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var value = match.Groups["value"].Value.Trim(' ', ':', '-', '–');
        return value.Length < 2 ? null : value;
    }

    private static int? FindPageNumber(string text, string needle)
    {
        var position = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (position < 0) return null;
        var priorText = text[..position];
        var pages = Regex.Matches(priorText, "--- Page (?<page>\\d+) ---");
        return pages.Count == 0 ? null : int.Parse(pages[^1].Groups["page"].Value);
    }

    private static int FindHeaderRow(IXLWorksheet sheet)
    {
        foreach (var row in sheet.RowsUsed().Take(20))
        {
            if (FindColumn(sheet, row.RowNumber(), "heading") > 0) return row.RowNumber();
        }
        return 0;
    }

    private static int FindColumn(IXLWorksheet sheet, int rowNumber, string normalizedHeader)
    {
        if (rowNumber == 0) return 0;
        return sheet.Row(rowNumber).CellsUsed()
            .FirstOrDefault(cell => NormalizeHeader(cell.GetString()) == normalizedHeader)?.Address.ColumnNumber ?? 0;
    }

    private static string NormalizeHeader(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static string InferEntityType(string heading)
    {
        var normalized = heading.ToUpperInvariant();
        if (normalized.Contains("VESSEL")) return "V";
        if (normalized.Contains("PORT") || normalized.Contains("PLACE") || normalized.Contains("COUNTRY")) return "U";
        if (normalized.Contains("DIRECTOR") || normalized.Contains("SIGNATORY") || normalized.Contains("SIGNATURE")) return "I";
        return "O";
    }
}
