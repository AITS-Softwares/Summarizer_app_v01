using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Summarizer.Api.Models;

namespace Summarizer.Api.Services;

/// <summary>
/// Reuses a successful Claude extraction for an identical document, template and model.
/// This is intentionally local to the application's protected file storage; it prevents
/// repeat client testing from spending another set of vision tokens on the same PDF.
/// </summary>
public sealed class ScreeningExtractionCache(IConfiguration configuration, IHostEnvironment environment, ILogger<ScreeningExtractionCache> logger)
{
    private const string ExtractorVersion = "claude-screening-v3";
    private readonly string _cacheDirectory = Path.GetFullPath(
        Path.Combine(configuration["Storage:FilesPath"] ?? "../../storage/files", "screening", "extraction-cache"),
        environment.ContentRootPath);

    public async Task<IReadOnlyCollection<SuggestedScreeningRow>?> TryGetAsync(
        string sourceHash, string templateRowsJson, ProviderSettings settings, CancellationToken cancellationToken)
    {
        var path = CachePath(sourceHash, templateRowsJson, settings);
        if (!File.Exists(path)) return null;
        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var rows = JsonSerializer.Deserialize<List<SuggestedScreeningRow>>(json);
            return rows is { Count: > 0 } ? rows : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            logger.LogWarning(exception, "Ignoring unreadable screening extraction cache entry {CachePath}", path);
            return null;
        }
    }

    public async Task StoreAsync(string sourceHash, string templateRowsJson, ProviderSettings settings,
        IReadOnlyCollection<SuggestedScreeningRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;
        Directory.CreateDirectory(_cacheDirectory);
        var path = CachePath(sourceHash, templateRowsJson, settings);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(rows), cancellationToken);
        File.Move(temporary, path, true);
    }

    private string CachePath(string sourceHash, string templateRowsJson, ProviderSettings settings)
    {
        var value = string.Join('|', ExtractorVersion, sourceHash, templateRowsJson,
            settings.ScreeningProviderMode, settings.ApiBaseUrl, settings.ApiModel, settings.LocalModel);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return Path.Combine(_cacheDirectory, $"{key}.json");
    }
}
