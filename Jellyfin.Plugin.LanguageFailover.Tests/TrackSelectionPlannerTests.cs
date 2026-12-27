using Jellyfin.Plugin.LanguageFailover.Configuration;
using Jellyfin.Plugin.LanguageFailover.Services;
using MediaBrowser.Model.Entities;
using Xunit;
using static Jellyfin.Plugin.LanguageFailover.Tests.MediaStreamBuilder;

namespace Jellyfin.Plugin.LanguageFailover.Tests;

public class TrackSelectionPlannerTests
{
    private readonly FakeLocalizationManager _loc = new();

    private static UserLanguagePreference Prefs(
        string[]? audio = null,
        string[]? subtitles = null,
        bool preferOriginal = false,
        bool forcedWhenAudioMatches = true) => new()
    {
        AudioLanguages = (audio ?? Array.Empty<string>()).ToList(),
        SubtitleLanguages = (subtitles ?? Array.Empty<string>()).ToList(),
        PreferOriginalAudio = preferOriginal,
        PreferForcedWhenAudioMatches = forcedWhenAudioMatches,
    };

    private TrackSelectionPlan Plan(MediaStream[] streams, UserLanguagePreference prefs, string? originalLanguage = null)
        => TrackSelectionPlanner.Plan(streams, prefs, originalLanguage, _loc);

    [Fact]
    public void OriginalAudioWinsOverThePriorityList()
    {
        var plan = Plan(
            new[] { Audio(1, "en"), Audio(2, "ja", title: "VO") },
            Prefs(audio: new[] { "en" }, preferOriginal: true));

        Assert.Equal(2, plan.AudioIndex);
        Assert.Equal("ja", plan.AudioLanguage);
        Assert.Equal("track title", plan.OriginalSignal);
    }

    [Fact]
    public void FallsBackToThePriorityListWhenNoTrackIsOriginal()
    {
        var plan = Plan(
            new[] { Audio(1, "en"), Audio(2, "ja") },
            Prefs(audio: new[] { "ja" }, preferOriginal: true));

        Assert.Equal(2, plan.AudioIndex);
        Assert.Null(plan.OriginalSignal);
    }

    [Fact]
    public void OriginalLanguageFromMetadataIsUsedWhenAsked()
    {
        var plan = Plan(
            new[] { Audio(1, "zh"), Audio(2, "de") },
            Prefs(audio: new[] { "zh" }, preferOriginal: true),
            originalLanguage: "de");

        Assert.Equal(2, plan.AudioIndex);
    }

    [Fact]
    public void LeavesAudioAloneAndReportsTheDefaultTrackWhenNothingMatches()
    {
        var plan = Plan(
            new[] { Audio(1, "fr"), Audio(2, "de") },
            Prefs(audio: new[] { "ja" }));

        Assert.Null(plan.AudioIndex);
        Assert.Equal("fr", plan.AudioLanguage);
    }

    [Fact]
    public void LeavesSubtitlesAloneWithoutSubtitlePreferences()
    {
        var plan = Plan(
            new[] { Audio(1, "ja"), Subtitle(2, "en") },
            Prefs(audio: new[] { "ja" }));

        Assert.Equal(SubtitleAction.None, plan.Subtitle);
        Assert.Null(plan.SubtitleIndex);
    }

    [Fact]
    public void SelectsTheBestSubtitleWhenTheAudioIsNotReadable()
    {
        var plan = Plan(
            new[] { Audio(1, "ja"), Subtitle(2, "fr"), Subtitle(3, "en") },
            Prefs(audio: new[] { "ja" }, subtitles: new[] { "en", "fr" }));

        Assert.Equal(SubtitleAction.Select, plan.Subtitle);
        Assert.Equal(3, plan.SubtitleIndex);
    }

    [Fact]
    public void SelectsAForcedTrackWhenTheAudioIsAlreadyReadable()
    {
        var plan = Plan(
            new[] { Audio(1, "fr"), Subtitle(2, "fr"), Subtitle(3, "fr", isForced: true) },
            Prefs(audio: new[] { "fr" }, subtitles: new[] { "fr" }));

        Assert.Equal(SubtitleAction.SelectForced, plan.Subtitle);
        Assert.Equal(3, plan.SubtitleIndex);
    }

    [Fact]
    public void DisablesSubtitlesWhenTheAudioIsReadableAndNothingIsForced()
    {
        var plan = Plan(
            new[] { Audio(1, "fr"), Subtitle(2, "fr") },
            Prefs(audio: new[] { "fr" }, subtitles: new[] { "fr" }));

        Assert.Equal(SubtitleAction.Disable, plan.Subtitle);
        Assert.Null(plan.SubtitleIndex);
    }

    [Fact]
    public void DisablesSubtitlesWhenForcedTracksAreNotWanted()
    {
        var plan = Plan(
            new[] { Audio(1, "fr"), Subtitle(2, "fr", isForced: true) },
            Prefs(audio: new[] { "fr" }, subtitles: new[] { "fr" }, forcedWhenAudioMatches: false));

        Assert.Equal(SubtitleAction.Disable, plan.Subtitle);
    }

    [Fact]
    public void UsesTheDefaultAudioTrackForTheSubtitleDecision()
    {
        var plan = Plan(
            new[] { Audio(1, "fr"), Subtitle(2, "fr") },
            Prefs(subtitles: new[] { "fr" }));

        Assert.Null(plan.AudioIndex);
        Assert.Equal(SubtitleAction.Disable, plan.Subtitle);
    }

    [Fact]
    public void ReportsWhenNoSubtitleMatches()
    {
        var plan = Plan(
            new[] { Audio(1, "ja"), Subtitle(2, "de") },
            Prefs(audio: new[] { "ja" }, subtitles: new[] { "en" }));

        Assert.Equal(SubtitleAction.NoMatch, plan.Subtitle);
        Assert.Null(plan.SubtitleIndex);
    }

    [Fact]
    public void CompleteSubtitlesBeatForcedOnesInABetterLanguage()
    {
        var streams = new[] { Audio(1, "ja"), Subtitle(2, "en", title: "Signs"), Subtitle(3, "fr") };
        var prefs = Prefs(audio: new[] { "ja" }, subtitles: new[] { "en", "fr" });

        Assert.Equal(3, Plan(streams, prefs).SubtitleIndex);

        prefs.PreferNonForcedSubtitles = false;
        Assert.Equal(2, Plan(streams, prefs).SubtitleIndex);
    }

    [Fact]
    public void ForcedSubtitlesInABetterLanguageDoNotBringBackTheOnesTheAudioCovers()
    {
        var plan = Plan(
            new[] { Audio(1, "fr"), Subtitle(2, "en", isForced: true), Subtitle(3, "fr") },
            Prefs(audio: new[] { "fr" }, subtitles: new[] { "en", "fr" }));

        Assert.Equal(SubtitleAction.Disable, plan.Subtitle);
    }

    [Fact]
    public void AnAudioOverrideWinsOverTheOriginalVersion()
    {
        var plan = TrackSelectionPlanner.Plan(
            new[] { Audio(1, "en"), Audio(2, "fr") },
            Prefs(audio: new[] { "fr" }, preferOriginal: true),
            "en",
            _loc,
            audioListFirst: true);

        Assert.Equal(2, plan.AudioIndex);
        Assert.Null(plan.OriginalSignal);
    }

    [Fact]
    public void TheOriginalVersionPlaysWhenTheOverrideLanguageIsMissing()
    {
        var plan = TrackSelectionPlanner.Plan(
            new[] { Audio(1, "de"), Audio(2, "en") },
            Prefs(audio: new[] { "fr" }, preferOriginal: true),
            "en",
            _loc,
            audioListFirst: true);

        Assert.Equal(2, plan.AudioIndex);
        Assert.NotNull(plan.OriginalSignal);
    }

    [Fact]
    public void CommentaryIsNotTheOriginalVersion()
    {
        var plan = Plan(
            new[] { Audio(1, "en", 6), Audio(2, "en", 2, "Commentary with the original cast") },
            Prefs(preferOriginal: true),
            originalLanguage: "en");

        Assert.Equal(1, plan.AudioIndex);
    }

    [Theory]
    [InlineData("Director's Commentary")]
    [InlineData("Commentaires du réalisateur")]
    [InlineData("Audiokommentar")]
    [InlineData("Comentario del director")]
    public void CommentaryTracksAreSkipped(string title)
    {
        var plan = Plan(
            new[]
            {
                Audio(1, "en", 2, title), Audio(2, "en", 2),
                Subtitle(3, "fr", title: title), Subtitle(4, "fr"),
            },
            Prefs(audio: new[] { "en" }, subtitles: new[] { "fr" }));

        Assert.Equal(2, plan.AudioIndex);
        Assert.Equal(4, plan.SubtitleIndex);
    }

    [Fact]
    public void ALanguageOnlyPresentAsCommentaryIsNotSelected()
    {
        var plan = Plan(
            new[] { Audio(1, "ja", 2), Audio(2, "en", 2, "Commentary") },
            Prefs(audio: new[] { "en", "ja" }));

        Assert.Equal(1, plan.AudioIndex);
    }

    [Fact]
    public void CommentaryIsKeptWhenEveryTrackIsOne()
    {
        var plan = Plan(
            new[] { Audio(1, "fr", 2, "French commentary"), Audio(2, "en", 2, "English commentary") },
            Prefs(audio: new[] { "en" }));

        Assert.Equal(2, plan.AudioIndex);
    }

    [Fact]
    public void OriginalAudioAloneIsEnoughToAct()
    {
        Assert.True(TrackSelectionPlanner.HasPreferences(Prefs(preferOriginal: true)));
        Assert.True(TrackSelectionPlanner.HasPreferences(Prefs(audio: new[] { "en" })));
        Assert.True(TrackSelectionPlanner.HasPreferences(Prefs(subtitles: new[] { "en" })));
        Assert.False(TrackSelectionPlanner.HasPreferences(Prefs()));
    }
}

public class SeriesOverrideTests
{
    private static readonly Guid SeriesId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private static UserLanguagePreference PrefsWith(SeriesLanguageOverride seriesOverride) => new()
    {
        AudioLanguages = new List<string> { "en" },
        SubtitleLanguages = new List<string> { "fr" },
        PreferOriginalAudio = true,
        PreferNonForcedSubtitles = false,
        PreferForcedWhenAudioMatches = false,
        SeriesOverrides = new List<SeriesLanguageOverride> { seriesOverride },
    };

    [Fact]
    public void FindsTheOverrideWhateverTheCaseOfTheStoredId()
    {
        var prefs = PrefsWith(new SeriesLanguageOverride { SeriesId = SeriesId.ToString("N").ToUpperInvariant() });

        Assert.NotNull(TrackSelectionPlanner.FindSeriesOverride(prefs, SeriesId));
    }

    [Fact]
    public void FindsNothingForAnotherSeries()
    {
        var prefs = PrefsWith(new SeriesLanguageOverride { SeriesId = SeriesId.ToString("N") });

        Assert.Null(TrackSelectionPlanner.FindSeriesOverride(prefs, Guid.NewGuid()));
    }

    [Fact]
    public void AnEmptyOverrideListInheritsTheGlobalOne()
    {
        var seriesOverride = new SeriesLanguageOverride
        {
            SeriesId = SeriesId.ToString("N"),
            AudioLanguages = new List<string> { "ja" },
        };

        var effective = TrackSelectionPlanner.ApplySeriesOverride(PrefsWith(seriesOverride), seriesOverride);

        Assert.Equal(new[] { "ja" }, effective.AudioLanguages);
        Assert.Equal(new[] { "fr" }, effective.SubtitleLanguages);
    }

    [Fact]
    public void KeepsTheUsersToggles()
    {
        var seriesOverride = new SeriesLanguageOverride { SeriesId = SeriesId.ToString("N") };

        var effective = TrackSelectionPlanner.ApplySeriesOverride(PrefsWith(seriesOverride), seriesOverride);

        Assert.True(effective.PreferOriginalAudio);
        Assert.False(effective.PreferNonForcedSubtitles);
        Assert.False(effective.PreferForcedWhenAudioMatches);
    }

    [Fact]
    public void WithoutAnOverrideTheGlobalListsApply()
    {
        var prefs = PrefsWith(new SeriesLanguageOverride { SeriesId = SeriesId.ToString("N") });

        var effective = TrackSelectionPlanner.ApplySeriesOverride(prefs, null);

        Assert.Equal(new[] { "en" }, effective.AudioLanguages);
        Assert.Equal(new[] { "fr" }, effective.SubtitleLanguages);
    }
}
