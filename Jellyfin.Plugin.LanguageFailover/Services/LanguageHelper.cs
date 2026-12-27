using System.Text.RegularExpressions;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.LanguageFailover.Services;

/// <summary>
/// An original-version audio stream, and the signal that identified it as such.
/// The signal is carried so the log says why a track was chosen, which is the first
/// question asked whenever the wrong one is.
/// </summary>
/// <param name="Index">The index of the chosen audio stream.</param>
/// <param name="Signal">How it was recognised: the container flag, the track title, or the item's original language.</param>
public readonly record struct OriginalAudioSelection(int Index, string Signal);

/// <summary>
/// Helper for language matching and stream selection.
/// </summary>
public static class LanguageHelper
{
    // "original" alone already covers "original audio/language/version" — the \b after it
    // matches before the following space, so listing those separately is unreachable.
    private static readonly Regex OriginalVersionRegex = new(
        @"\b(original|version\s+originale|v\.?\s*o\.?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ForcedSubtitleRegex = new(
        @"\b(forced|forc[ée]e?s?|forzado(?:s)?|forzat[io]|erzwungen)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Guards against false positives like "non-forced", "non forcé", "not forced".
    private static readonly Regex NonForcedSubtitleRegex = new(
        @"\b(?:non|not)[\s-]?forc",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Anime releases label their forced-equivalent track by naming it rather than setting the
    // container flag. Sometimes that name is the pair — Signs & Songs, Songs and Signs, S&S,
    // S+S, SnS — and just as often it is "Signs" or "Signs Only" on its own, which is what
    // releases such as Yameii ship. The lookarounds stand in for \b, which cannot bracket "&";
    // they also keep "signs" from matching inside "Designs" and "S&S" inside "SS&S".
    private static readonly Regex SignsAndSongsRegex = new(
        @"(?<![\p{L}\p{N}])(?:s\s*[&+n]\s*s|signs(?:\s*(?:&|and|/)\s*songs)?|songs\s*(?:&|and|/)\s*signs)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Fansub groups name their complete track "Full + Signs" or "Dialogue + Signs & Songs":
    // those carry every line of dialog, so a signs keyword alongside them is not forced.
    private static readonly Regex CompleteTrackRegex = new(
        @"\b(?:full|dialogues?|dialogs?|complete)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CommentaryRegex = new(
        @"\b(?:commentar(?:y|ies)|commentaires?|comentarios?|\w*kommentare?|commento)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Leaves out the tracks titled as commentary, unless every track of that type is one.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <returns>The streams worth selecting.</returns>
    public static IReadOnlyList<MediaStream> WithoutCommentary(IReadOnlyList<MediaStream> streams)
    {
        var typesWithRegularTracks = streams.Where(s => !IsCommentary(s)).Select(s => s.Type).ToHashSet();
        return streams.Where(s => !IsCommentary(s) || !typesWithRegularTracks.Contains(s.Type)).ToList();
    }

    /// <summary>
    /// Leaves out forced subtitles when a complete track exists in any preferred language.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="preferredLanguages">Ordered subtitle language codes.</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <returns>The streams to choose subtitles from.</returns>
    public static IReadOnlyList<MediaStream> WithoutForcedWhenCompleteExists(
        IReadOnlyList<MediaStream> streams,
        IList<string> preferredLanguages,
        ILocalizationManager localizationManager)
    {
        var others = streams.Where(s => s.Type != MediaStreamType.Subtitle || !IsForcedSubtitle(s)).ToList();
        return BestAvailableSubtitlePriority(others, preferredLanguages, localizationManager) is null ? streams : others;
    }

    private static bool IsCommentary(MediaStream stream)
        => !string.IsNullOrEmpty(stream.Title) && CommentaryRegex.IsMatch(stream.Title);

    /// <summary>
    /// Determines whether a subtitle stream is "forced".
    /// Many media files do not set the container forced disposition flag and instead
    /// indicate it only in the stream title (e.g. "Forced", "Forcé", or the anime
    /// "Signs", "Signs &amp; Songs" or "S&amp;S"), so this checks both
    /// the <see cref="MediaStream.IsForced"/> flag and forced keywords in the stream title
    /// and the composed display title.
    /// </summary>
    /// <param name="stream">The subtitle stream to inspect.</param>
    /// <returns>True if the stream is forced.</returns>
    public static bool IsForcedSubtitle(MediaStream stream)
    {
        if (stream.IsForced)
        {
            return true;
        }

        return TitleIndicatesForced(stream.Title) || TitleIndicatesForced(stream.DisplayTitle);
    }

    private static bool TitleIndicatesForced(string? title)
    {
        if (string.IsNullOrEmpty(title))
        {
            return false;
        }

        // A title that explicitly negates "forced" (e.g. "Non-Forced", "Full / not forced")
        // describes a complete track, so do not treat it as forced.
        if (NonForcedSubtitleRegex.IsMatch(title))
        {
            return false;
        }

        if (ForcedSubtitleRegex.IsMatch(title))
        {
            return true;
        }

        return SignsAndSongsRegex.IsMatch(title) && !CompleteTrackRegex.IsMatch(title);
    }

    /// <summary>
    /// Checks if a stream's language matches a preferred language code,
    /// handling ISO 639-1 (2-letter) and ISO 639-2 (3-letter) cross-matching.
    /// </summary>
    /// <param name="streamLanguage">The language code from the media stream.</param>
    /// <param name="preferredLanguage">The user's preferred language code.</param>
    /// <param name="localizationManager">The localization manager for language info lookup.</param>
    /// <returns>True if the languages match.</returns>
    public static bool LanguageMatches(string? streamLanguage, string preferredLanguage, ILocalizationManager localizationManager)
    {
        if (string.IsNullOrEmpty(streamLanguage) || string.IsNullOrEmpty(preferredLanguage))
        {
            return false;
        }

        // Direct match (case-insensitive)
        if (streamLanguage.Equals(preferredLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Cross-format match: resolve each side's culture and look for the other side's
        // code among its known ISO names. Both directions are tried because media may be
        // tagged in either format and the preference list is stored in either format.
        return CultureKnowsCode(localizationManager.FindLanguageInfo(streamLanguage), preferredLanguage)
               || CultureKnowsCode(localizationManager.FindLanguageInfo(preferredLanguage), streamLanguage);
    }

    /// <summary>
    /// Determines whether a resolved culture is known under the given ISO code,
    /// in either the 2-letter or any of its 3-letter forms.
    /// </summary>
    private static bool CultureKnowsCode(CultureDto? culture, string code)
    {
        if (culture is null)
        {
            return false;
        }

        if (code.Equals(culture.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase)
            || code.Equals(culture.ThreeLetterISOLanguageName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (culture.ThreeLetterISOLanguageNames is null)
        {
            return false;
        }

        foreach (var known in culture.ThreeLetterISOLanguageNames)
        {
            if (code.Equals(known, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Selects the audio stream that carries the original version, trying three signals in
    /// order of trustworthiness: the container's "original" disposition, an "Original" /
    /// "VO" / "Version Originale" keyword in the track title, and finally the item's own
    /// original language from its metadata. Among equally original tracks, the one with the
    /// highest channel count wins.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="originalLanguage">The item's original language, or null when unknown.</param>
    /// <param name="localizationManager">The localization manager, for ISO 639 matching.</param>
    /// <returns>The chosen stream and the signal that found it, or null if no signal did.</returns>
    public static OriginalAudioSelection? SelectOriginalAudioStream(
        IReadOnlyList<MediaStream> streams,
        string? originalLanguage,
        ILocalizationManager localizationManager)
    {
        var audio = streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
        if (audio.Count == 0)
        {
            return null;
        }

        // What the track itself claims comes first. The container's own "original"
        // disposition is the machine-readable one, so it wins over a title, the same way
        // the forced flag wins over a forced keyword.
        var flagged = audio.Where(s => s.IsOriginal).ToList();
        if (flagged.Count > 0)
        {
            return new OriginalAudioSelection(BestOf(flagged), "container flag");
        }

        var titled = audio
            .Where(s => !string.IsNullOrEmpty(s.Title) && OriginalVersionRegex.IsMatch(s.Title))
            .ToList();
        if (titled.Count > 0)
        {
            return new OriginalAudioSelection(BestOf(titled), "track title");
        }

        // Nothing on any track says which one is original, which is the normal state of a
        // release carrying a dozen untitled dubs. The item's metadata knows the answer, and
        // it is the only signal that does: a German film stays German here even though the
        // viewer's priority list has never heard of German.
        if (!string.IsNullOrEmpty(originalLanguage))
        {
            var spoken = audio
                .Where(s => LanguageMatches(s.Language, originalLanguage, localizationManager))
                .ToList();

            if (spoken.Count > 0)
            {
                return new OriginalAudioSelection(BestOf(spoken), "original language " + originalLanguage);
            }
        }

        return null;
    }

    /// <summary>
    /// Among equally original tracks, the one with the most channels wins.
    /// </summary>
    private static int BestOf(List<MediaStream> matches)
        => matches.OrderByDescending(s => s.Channels ?? 0).First().Index;

    /// <summary>
    /// Selects a forced subtitle stream in the given language, if available.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="language">The language the subtitle must be in.</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <returns>The index of the first forced subtitle matching the language, or null.</returns>
    public static int? SelectForcedSubtitleForLanguage(
        IReadOnlyList<MediaStream> streams,
        string language,
        ILocalizationManager localizationManager)
    {
        var forced = streams
            .Where(s => s.Type == MediaStreamType.Subtitle && IsForcedSubtitle(s))
            .FirstOrDefault(s => LanguageMatches(s.Language, language, localizationManager));

        return forced?.Index;
    }

    /// <summary>
    /// Selects the best audio stream index based on the user's language priority list.
    /// Among streams matching the same language, prefers higher channel count (surround over stereo).
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="preferredLanguages">Ordered language codes (index 0 = highest priority).</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <returns>The best audio stream index, or null if no match found.</returns>
    public static int? SelectBestAudioStream(
        IReadOnlyList<MediaStream> streams,
        IList<string> preferredLanguages,
        ILocalizationManager localizationManager)
        => SelectByLanguagePriority(
            streams,
            MediaStreamType.Audio,
            preferredLanguages,
            localizationManager,
            // Prefer highest channel count (e.g., 7.1 > 5.1 > stereo)
            matches => matches.OrderByDescending(s => s.Channels ?? 0).First());

    /// <summary>
    /// Selects the best subtitle stream index based on the user's language priority list.
    /// When preferNonForced is true, prefers non-forced (complete) subtitles over forced ones.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="preferredLanguages">Ordered language codes (index 0 = highest priority).</param>
    /// <param name="preferNonForced">If true, prefer non-forced subtitles when available.</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <returns>The best subtitle stream index, or null if no match found.</returns>
    public static int? SelectBestSubtitleStream(
        IReadOnlyList<MediaStream> streams,
        IList<string> preferredLanguages,
        bool preferNonForced,
        ILocalizationManager localizationManager)
        => SelectByLanguagePriority(
            streams,
            MediaStreamType.Subtitle,
            preferredLanguages,
            localizationManager,
            matches => preferNonForced
                // Fall back to any match (including forced) if no non-forced is available.
                ? matches.FirstOrDefault(s => !IsForcedSubtitle(s)) ?? matches[0]
                : matches[0]);

    /// <summary>
    /// Returns the position of <paramref name="language"/> in the preference list,
    /// or null if the list does not contain it.
    /// </summary>
    /// <param name="preferredLanguages">Ordered language codes (index 0 = highest priority).</param>
    /// <param name="language">The language code to locate.</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <returns>The zero-based priority, or null.</returns>
    public static int? PriorityOf(
        IList<string> preferredLanguages,
        string? language,
        ILocalizationManager localizationManager)
    {
        if (string.IsNullOrEmpty(language))
        {
            return null;
        }

        for (var i = 0; i < preferredLanguages.Count; i++)
        {
            if (LanguageMatches(language, preferredLanguages[i], localizationManager))
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the position of the highest-priority language that actually has a
    /// subtitle stream available, or null if none of the preferred languages does.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="preferredLanguages">Ordered language codes (index 0 = highest priority).</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <returns>The zero-based priority of the best available subtitle language, or null.</returns>
    public static int? BestAvailableSubtitlePriority(
        IReadOnlyList<MediaStream> streams,
        IList<string> preferredLanguages,
        ILocalizationManager localizationManager)
    {
        for (var i = 0; i < preferredLanguages.Count; i++)
        {
            var lang = preferredLanguages[i];
            foreach (var stream in streams)
            {
                if (stream.Type == MediaStreamType.Subtitle
                    && LanguageMatches(stream.Language, lang, localizationManager))
                {
                    return i;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Decides whether the selected audio makes subtitles unnecessary.
    /// <para>
    /// Subtitles are redundant only when the audio is in a language the user ranks
    /// at least as highly as the best subtitle language actually available. With
    /// subtitle preferences [en, fr] and French audio, English subtitles are still
    /// wanted — English outranks French — so this returns false; if only French
    /// subtitles exist, it returns true.
    /// </para>
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="subtitleLanguages">Ordered subtitle language codes.</param>
    /// <param name="audioLanguage">The language of the selected audio stream.</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <returns>True if subtitles should be suppressed (disabled, or reduced to forced).</returns>
    public static bool AudioMakesSubtitlesRedundant(
        IReadOnlyList<MediaStream> streams,
        IList<string> subtitleLanguages,
        string? audioLanguage,
        ILocalizationManager localizationManager)
    {
        var audioPriority = PriorityOf(subtitleLanguages, audioLanguage, localizationManager);
        if (audioPriority is null)
        {
            // The audio is in a language the user does not read; they want subtitles.
            return false;
        }

        var bestAvailable = BestAvailableSubtitlePriority(streams, subtitleLanguages, localizationManager);

        // Nothing better is on offer, so subtitles would only repeat the audio.
        return bestAvailable is null || audioPriority <= bestAvailable;
    }

    /// <summary>
    /// Returns the language of the audio stream a client plays when the plugin sends
    /// no selection: the stream flagged default, otherwise the first audio stream.
    /// Best-effort — the client has the last word — but far better than assuming the
    /// audio language is unknown.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <returns>The presumed audio language, or null if the item has no audio.</returns>
    public static string? GetDefaultAudioLanguage(IReadOnlyList<MediaStream> streams)
    {
        var audioStreams = streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
        if (audioStreams.Count == 0)
        {
            return null;
        }

        var chosen = audioStreams.FirstOrDefault(s => s.IsDefault) ?? audioStreams[0];
        return chosen.Language;
    }

    /// <summary>
    /// Walks the preference list in order and returns the index of the stream chosen by
    /// <paramref name="pickAmongMatches"/> from the first language that has any match.
    /// Language priority always wins: a tie-break never promotes a lower-priority language.
    /// </summary>
    /// <param name="streams">All media streams for the item.</param>
    /// <param name="type">The stream type to consider.</param>
    /// <param name="preferredLanguages">Ordered language codes (index 0 = highest priority).</param>
    /// <param name="localizationManager">The localization manager.</param>
    /// <param name="pickAmongMatches">Tie-break applied to the non-empty matches of one language.</param>
    /// <returns>The selected stream index, or null if no language matched.</returns>
    private static int? SelectByLanguagePriority(
        IReadOnlyList<MediaStream> streams,
        MediaStreamType type,
        IList<string> preferredLanguages,
        ILocalizationManager localizationManager,
        Func<List<MediaStream>, MediaStream> pickAmongMatches)
    {
        var candidates = streams.Where(s => s.Type == type).ToList();
        if (candidates.Count == 0 || preferredLanguages.Count == 0)
        {
            return null;
        }

        foreach (var lang in preferredLanguages)
        {
            var matches = candidates
                .Where(s => LanguageMatches(s.Language, lang, localizationManager))
                .ToList();

            if (matches.Count > 0)
            {
                return pickAmongMatches(matches).Index;
            }
        }

        return null;
    }
}
