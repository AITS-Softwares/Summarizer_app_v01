namespace Summarizer.Api.Services;

/// <summary>
/// Deliberately explicit release marker. It is returned by the deployed API so an
/// administrator can confirm which backend is actually serving requests.
/// </summary>
public static class BuildInfo
{
    public const string Version = "2026.12.22.8";
    public const string ReleaseName = "consolidated-export";
}
