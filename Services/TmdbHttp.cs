using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// The TMDB requests enrichment and artwork share. Any failure of one
/// request (no answer in time, an error status, a body that isn't a JSON
/// object) is "lookup failed" for that one title, never an exception that
/// stops a whole run.
/// </summary>
internal static class TmdbHttp
{
    /// <summary>
    /// TMDB's API address.
    /// </summary>
    public const string ApiBase = "https://api.themoviedb.org/3";

    /// <summary>
    /// Asks TMDB whether <paramref name="apiKey"/> works, waiting at most
    /// ten seconds.
    /// </summary>
    /// <param name="httpClient">An <see cref="HttpClient"/> the caller owns.</param>
    /// <param name="apiKey">The key to test.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the key works, and a plain answer.</returns>
    public static async Task<(bool Ok, string Message)> TestKeyAsync(HttpClient httpClient, string? apiKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return (false, "No key set.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await httpClient
                .GetAsync($"{ApiBase}/configuration?api_key={Uri.EscapeDataString(apiKey.Trim())}", HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return (true, "Key accepted.");
            }

            return response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? (false, "TMDB rejected the key.")
                : (false, $"TMDB answered {(int)response.StatusCode}. Try again later.");
        }
        catch (Exception ex) when (IsLookupFailure(ex, cancellationToken))
        {
            return (false, "TMDB didn't answer. Try again later.");
        }
    }

    /// <summary>
    /// Fetches <paramref name="url"/> and parses it as a JSON object.
    /// </summary>
    /// <param name="httpClient">An <see cref="HttpClient"/> the caller owns.</param>
    /// <param name="url">The request URL (it carries the API key, so it is never logged).</param>
    /// <param name="cancellationToken">The cancellation token; only this cancelling stops the caller.</param>
    /// <param name="logger">Optional; a failed request is logged at Warning, without the URL.</param>
    /// <returns>The response's root object, or <see langword="null"/> when the lookup failed.</returns>
    public static async Task<JsonElement?> GetJsonObjectAsync(HttpClient httpClient, string url, CancellationToken cancellationToken, ILogger? logger = null)
    {
        try
        {
            using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("TMDB answered {Status}.", (int)response.StatusCode);
                return null;
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                logger?.LogWarning("TMDB answered with {Kind} instead of an object.", json.RootElement.ValueKind);
                return null;
            }

            return json.RootElement.Clone();
        }
        catch (Exception ex) when (IsLookupFailure(ex, cancellationToken))
        {
            logger?.LogWarning("TMDB request failed ({Kind}): {Message}", ex.GetType().Name, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="ex"/> means one request failed rather than
    /// the run being stopped. HttpClient reports its own timeout as a
    /// <see cref="TaskCanceledException"/>, so a cancellation only counts as
    /// the run being stopped when <paramref name="cancellationToken"/> says so.
    /// </summary>
    /// <param name="ex">The exception.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns><see langword="true"/> when it is a failed lookup.</returns>
    public static bool IsLookupFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or JsonException or IOException
        || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);
}
