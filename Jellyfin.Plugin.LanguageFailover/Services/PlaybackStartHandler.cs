using System.Globalization;
using Jellyfin.Plugin.LanguageFailover.Configuration;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanguageFailover.Services;

/// <summary>
/// Handles playback start events to enforce per-user language preferences.
/// </summary>
public partial class PlaybackStartHandler : IEventConsumer<PlaybackStartEventArgs>
{
    /// <summary>
    /// Some clients (notably TV apps) revert commands that arrive before their player is ready.
    /// Do not lower without testing on a real TV client.
    /// </summary>
    private static readonly TimeSpan PlayerInitDelay = TimeSpan.FromMilliseconds(1500);

    private static readonly TimeSpan BetweenCommandsDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// An audio change can reload the stream and drop the subtitles; these are the waits before each check.
    /// </summary>
    private static readonly TimeSpan[] SubtitleCheckDelays = { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5) };

    private const int SubtitlesDisabledIndex = -1;

    private readonly ISessionManager _sessionManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILocalizationManager _localizationManager;
    private readonly ILogger<PlaybackStartHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackStartHandler"/> class.
    /// </summary>
    public PlaybackStartHandler(
        ISessionManager sessionManager,
        IMediaSourceManager mediaSourceManager,
        ILocalizationManager localizationManager,
        ILogger<PlaybackStartHandler> logger)
    {
        _sessionManager = sessionManager;
        _mediaSourceManager = mediaSourceManager;
        _localizationManager = localizationManager;
        _logger = logger;
    }

    internal Func<TimeSpan, Task> Wait { get; init; } = Task.Delay;

    /// <inheritdoc />
    public Task OnEvent(PlaybackStartEventArgs eventArgs)
    {
        try
        {
            Handle(eventArgs);
        }
        catch (Exception ex)
        {
            LogUnhandledError(ex);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether the session still plays the item and source a playback start was raised for.
    /// </summary>
    /// <param name="nowPlayingItemId">The session's current item, or null when stopped.</param>
    /// <param name="nowPlayingMediaSourceId">The session's current media source, if known.</param>
    /// <param name="itemId">The item the event was raised for.</param>
    /// <param name="mediaSourceId">The media source the event was raised for, if known.</param>
    /// <returns>False once the session has stopped or moved on to another item or version.</returns>
    public static bool IsStillPlaying(Guid? nowPlayingItemId, string? nowPlayingMediaSourceId, Guid itemId, string? mediaSourceId)
    {
        if (nowPlayingItemId != itemId)
        {
            return false;
        }

        if (string.IsNullOrEmpty(nowPlayingMediaSourceId) || string.IsNullOrEmpty(mediaSourceId))
        {
            return true;
        }

        return Guid.TryParse(nowPlayingMediaSourceId, out var now) && Guid.TryParse(mediaSourceId, out var started)
            ? now == started
            : string.Equals(nowPlayingMediaSourceId, mediaSourceId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStillPlaying(SessionInfo session, Guid itemId, string? mediaSourceId)
        => IsStillPlaying(session.NowPlayingItem?.Id, session.PlayState?.MediaSourceId, itemId, mediaSourceId);

    private void Handle(PlaybackStartEventArgs eventArgs)
    {
        if (eventArgs.Item is null || eventArgs.Session is null)
        {
            return;
        }

        if (eventArgs.Users is null || eventArgs.Users.Count == 0)
        {
            return;
        }

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return;
        }

        var userKey = eventArgs.Users[0].Id.ToString("N");

        var prefs = config.UserPreferences.Find(p => string.Equals(p.UserId, userKey, StringComparison.OrdinalIgnoreCase));
        if (prefs is null || !prefs.Enabled)
        {
            return;
        }

        SeriesLanguageOverride? seriesOverride = null;
        if (eventArgs.Item is Episode episode && episode.Series is not null)
        {
            seriesOverride = TrackSelectionPlanner.FindSeriesOverride(prefs, episode.Series.Id);
        }

        var effectivePrefs = TrackSelectionPlanner.ApplySeriesOverride(prefs, seriesOverride);

        if (seriesOverride is not null && _logger.IsEnabled(LogLevel.Debug))
        {
            LogSeriesOverride(
                seriesOverride.SeriesName,
                string.Join(", ", effectivePrefs.AudioLanguages),
                string.Join(", ", effectivePrefs.SubtitleLanguages));
        }

        if (!TrackSelectionPlanner.HasPreferences(effectivePrefs))
        {
            return;
        }

        // An item with several versions has one BaseItem per file, and the session may be on
        // another one than eventArgs.Item. MediaSourceId is not a Guid for live streams.
        var streamOwnerId = Guid.TryParse(eventArgs.MediaSourceId, out var mediaSourceId) && mediaSourceId != Guid.Empty
            ? mediaSourceId
            : eventArgs.Item.Id;

        var streams = _mediaSourceManager.GetMediaStreams(streamOwnerId);
        if (streams.Count == 0 && streamOwnerId != eventArgs.Item.Id)
        {
            streams = _mediaSourceManager.GetMediaStreams(eventArgs.Item.Id);
        }

        if (streams.Count == 0)
        {
            LogNoStreams(eventArgs.Item.Id);
            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            LogProcessing(
                eventArgs.Item.Name,
                userKey,
                string.Join(", ", effectivePrefs.AudioLanguages),
                string.Join(", ", effectivePrefs.SubtitleLanguages));
        }

        var plan = TrackSelectionPlanner.Plan(
            streams,
            effectivePrefs,
            eventArgs.Item.GetInheritedOriginalLanguage(),
            _localizationManager,
            audioListFirst: seriesOverride?.AudioLanguages.Count > 0);

        // Jellyfin awaits each consumer while the client's playback report waits for its response,
        // so the delayed part runs detached.
        _ = ApplyPlanAsync(plan, effectivePrefs, eventArgs.Session, eventArgs.Item.Id, eventArgs.Item.Name, eventArgs.MediaSourceId);
    }

    internal async Task ApplyPlanAsync(
        TrackSelectionPlan plan,
        UserLanguagePreference prefs,
        SessionInfo session,
        Guid itemId,
        string? itemName,
        string? mediaSourceId)
    {
        try
        {
            await Wait(PlayerInitDelay).ConfigureAwait(false);

            if (!IsStillPlaying(session, itemId, mediaSourceId))
            {
                LogPlaybackMovedOn(itemName);
                return;
            }

            var subtitlesBefore = session.PlayState?.SubtitleStreamIndex;

            // Android TV first reports the track its player picked, then switches to the server default.
            var currentAudio = session.Client?.Contains("Android TV", StringComparison.OrdinalIgnoreCase) == true
                ? null
                : session.PlayState?.AudioStreamIndex;
            var audioChanged = await ApplyAudio(plan, prefs, session.Id, itemName, currentAudio).ConfigureAwait(false);

            await Wait(BetweenCommandsDelay).ConfigureAwait(false);

            if (!IsStillPlaying(session, itemId, mediaSourceId))
            {
                LogPlaybackMovedOn(itemName);
                return;
            }

            await ApplySubtitles(plan, prefs, session.Id, itemName).ConfigureAwait(false);

            var (audio, subtitles) = Describe(plan, audioChanged);
            if ((audio is not null || subtitles is not null) && _logger.IsEnabled(LogLevel.Information))
            {
                LogApplied(itemName, audio ?? "unchanged", subtitles ?? "unchanged");
            }

            if (audioChanged)
            {
                await RestoreLostSubtitles(plan, prefs, session, itemId, itemName, mediaSourceId, subtitlesBefore).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            LogUnhandledError(ex);
        }
    }

    /// <summary>
    /// Whether the session fell back from the planned subtitles. Any other track is taken as the viewer's choice.
    /// </summary>
    /// <param name="planned">The planned index, -1 for off.</param>
    /// <param name="before">The index reported before any command was sent.</param>
    /// <param name="reported">The index reported now.</param>
    /// <returns>True when the subtitle command should be sent again.</returns>
    public static bool SubtitlesWereLost(int planned, int? before, int? reported)
    {
        var now = reported ?? SubtitlesDisabledIndex;
        return now != planned && (now == SubtitlesDisabledIndex || now == before);
    }

    private async Task RestoreLostSubtitles(
        TrackSelectionPlan plan,
        UserLanguagePreference prefs,
        SessionInfo session,
        Guid itemId,
        string? itemName,
        string? mediaSourceId,
        int? subtitlesBefore)
    {
        var planned = plan.Subtitle == SubtitleAction.Disable ? SubtitlesDisabledIndex : plan.SubtitleIndex;
        if (planned is null)
        {
            return;
        }

        foreach (var delay in SubtitleCheckDelays)
        {
            await Wait(delay).ConfigureAwait(false);

            // The stop report of the reloaded stream can arrive after the new one started.
            if (session.NowPlayingItem is null)
            {
                continue;
            }

            if (!IsStillPlaying(session, itemId, mediaSourceId)
                || !SubtitlesWereLost(planned.Value, subtitlesBefore, session.PlayState?.SubtitleStreamIndex))
            {
                return;
            }

            LogSubtitlesLost(itemName);
            await ApplySubtitles(plan, prefs, session.Id, itemName).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Describes what a plan changes, for the one log line written per playback.
    /// </summary>
    /// <param name="plan">The plan.</param>
    /// <param name="audioSent">Whether the audio command was sent, false when the track was already playing.</param>
    /// <returns>The audio and subtitle changes, each null when that track is left alone.</returns>
    public static (string? Audio, string? Subtitles) Describe(TrackSelectionPlan plan, bool audioSent = true)
    {
        string? audio = null;
        if (plan.AudioIndex is int audioIndex)
        {
            var language = plan.AudioLanguage ?? "unknown";
            audio = plan.OriginalSignal is null
                ? $"#{audioIndex} ({language})"
                : $"#{audioIndex} ({language}, original via {plan.OriginalSignal})";

            if (!audioSent)
            {
                audio += ", already playing";
            }
        }

        var subtitles = plan.Subtitle switch
        {
            SubtitleAction.Select => $"#{plan.SubtitleIndex}",
            SubtitleAction.SelectForced => $"#{plan.SubtitleIndex} (forced)",
            SubtitleAction.Disable => "off",
            _ => null,
        };

        return (audio, subtitles);
    }

    internal async Task<bool> ApplyAudio(TrackSelectionPlan plan, UserLanguagePreference prefs, string sessionId, string? itemName, int? currentAudioIndex)
    {
        if (plan.AudioIndex is not int index)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                LogNoAudioSelected(itemName, string.Join(", ", prefs.AudioLanguages), plan.AudioLanguage ?? "unknown");
            }

            return false;
        }

        // A redundant command can reopen an HLS stream and race the subtitle command.
        if (index == currentAudioIndex)
        {
            return false;
        }

        if (plan.OriginalSignal is not null)
        {
            LogSelectedOriginalAudio(index, itemName, plan.OriginalSignal);
        }

        LogSettingAudio(index, plan.AudioLanguage ?? "unknown", itemName);

        await SendStreamIndexCommand(GeneralCommandType.SetAudioStreamIndex, index, sessionId).ConfigureAwait(false);
        return true;
    }

    private async Task ApplySubtitles(TrackSelectionPlan plan, UserLanguagePreference prefs, string sessionId, string? itemName)
    {
        switch (plan.Subtitle)
        {
            case SubtitleAction.SelectForced when plan.SubtitleIndex is int forced:
                LogSelectingForcedSubtitle(plan.AudioLanguage, forced, itemName);
                await SendStreamIndexCommand(GeneralCommandType.SetSubtitleStreamIndex, forced, sessionId).ConfigureAwait(false);
                break;

            case SubtitleAction.Disable:
                LogDisablingSubtitles(plan.AudioLanguage, itemName);
                await SendStreamIndexCommand(GeneralCommandType.SetSubtitleStreamIndex, SubtitlesDisabledIndex, sessionId).ConfigureAwait(false);
                break;

            case SubtitleAction.Select when plan.SubtitleIndex is int index:
                LogSettingSubtitle(index, itemName);
                await SendStreamIndexCommand(GeneralCommandType.SetSubtitleStreamIndex, index, sessionId).ConfigureAwait(false);
                break;

            case SubtitleAction.NoMatch when _logger.IsEnabled(LogLevel.Debug):
                LogNoSubtitleMatch(itemName, string.Join(", ", prefs.SubtitleLanguages));
                break;
        }
    }

    private Task SendStreamIndexCommand(GeneralCommandType commandType, int index, string sessionId)
    {
        var command = new GeneralCommand
        {
            Name = commandType,
            Arguments = { ["Index"] = index.ToString(CultureInfo.InvariantCulture) }
        };

        return _sessionManager.SendGeneralCommand(string.Empty, sessionId, command, CancellationToken.None);
    }
}
