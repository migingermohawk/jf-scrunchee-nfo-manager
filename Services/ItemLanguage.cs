using System;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// The metadata language and country Jellyfin uses for a title: its own,
/// else its library's, else the server's (Dashboard > General). TMDB text
/// and posters follow the language, the age rating the country (NFO-13).
/// </summary>
internal static class ItemLanguage
{
    /// <summary>
    /// The title's metadata language, for example "de" or "pt-BR".
    /// </summary>
    /// <param name="item">The title.</param>
    /// <returns>The language, or <see langword="null"/> when none is set.</returns>
    public static string? Language(BaseItem item) =>
        Resolve(item.PreferredMetadataLanguage, item.GetPreferredMetadataLanguage);

    /// <summary>
    /// The title's metadata country, for example "DE".
    /// </summary>
    /// <param name="item">The title.</param>
    /// <returns>The country code, or <see langword="null"/> when none is set.</returns>
    public static string? Country(BaseItem item) =>
        Resolve(item.PreferredMetadataCountryCode, item.GetPreferredMetadataCountryCode);

    /// <summary>
    /// The two-letter language TMDB tags images with: "pt" for "pt-BR".
    /// </summary>
    /// <param name="language">A language such as "de" or "pt-BR".</param>
    /// <returns>The lower-case two-letter code, or <see langword="null"/>.</returns>
    public static string? TwoLetter(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var code = language.Trim().Split('-', '_')[0];
        return code.Length == 0 ? null : code.ToLowerInvariant();
    }

    /// <summary>
    /// Whether <paramref name="language"/> is English (or not set, which
    /// TMDB answers in English).
    /// </summary>
    /// <param name="language">A language such as "en" or "en-GB".</param>
    /// <returns><see langword="true"/> for English or nothing.</returns>
    public static bool IsEnglish(string? language) => TwoLetter(language) is null or "en";

    private static string? Resolve(string? own, Func<string?> lookup)
    {
        if (!string.IsNullOrWhiteSpace(own))
        {
            return own;
        }

        // Jellyfin's lookup walks the parents and the library through
        // services it sets when the server starts; without them (tests)
        // there is nothing to look up.
        if (BaseItem.LibraryManager is null || BaseItem.ConfigurationManager is null)
        {
            return null;
        }

        var value = lookup();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
