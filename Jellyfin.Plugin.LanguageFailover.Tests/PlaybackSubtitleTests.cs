using System.Reflection;
using Jellyfin.Plugin.LanguageFailover.Configuration;
using Jellyfin.Plugin.LanguageFailover.Services;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.LanguageFailover.Tests;

public class PlaybackSubtitleTests
{
    private static readonly Guid Item = Guid.NewGuid();

    [Theory]
    [InlineData(3, null, null, true)]
    [InlineData(3, 5, 5, true)]
    [InlineData(3, 5, -1, true)]
    [InlineData(3, 5, 3, false)]
    [InlineData(3, 5, 7, false)]
    [InlineData(-1, 5, 5, true)]
    [InlineData(-1, 5, null, false)]
    [InlineData(-1, 5, 7, false)]
    public void DetectsLostSubtitles(int planned, int? before, int? reported, bool expected)
        => Assert.Equal(expected, PlaybackStartHandler.SubtitlesWereLost(planned, before, reported));

    [Fact]
    public async Task ResendsSubtitlesLostToAnAudioChange()
    {
        var commands = await Play(currentAudio: 1, reportedSubtitles: new int?[] { null, 3 });

        Assert.Equal(
            new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex, GeneralCommandType.SetSubtitleStreamIndex },
            commands);
    }

    [Fact]
    public async Task KeepsCheckingThroughALateStopReport()
    {
        var commands = await Play(currentAudio: 1, reportedSubtitles: new int?[] { null, -1, 3 }, stoppedAtFirstCheck: true);

        Assert.Equal(
            new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex, GeneralCommandType.SetSubtitleStreamIndex },
            commands);
    }

    [Fact]
    public async Task DoesNotResendSubtitlesThatHeld()
    {
        var commands = await Play(currentAudio: 1, reportedSubtitles: new int?[] { 3, null });

        Assert.Equal(new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex }, commands);
    }

    [Fact]
    public async Task DoesNotCheckWhenTheAudioDidNotChange()
    {
        var commands = await Play(currentAudio: 2, reportedSubtitles: new int?[] { null, null });

        Assert.Equal(new[] { GeneralCommandType.SetSubtitleStreamIndex }, commands);
    }

    [Fact]
    public async Task AlwaysSendsTheAudioToAndroidTv()
    {
        var commands = await Play(currentAudio: 2, reportedSubtitles: new int?[] { 3 }, client: "Jellyfin for Android TV");

        Assert.Equal(new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex }, commands);
    }

    [Fact]
    public async Task DoesNotResendOnceAnotherItemPlays()
    {
        var commands = await Play(currentAudio: 1, reportedSubtitles: new int?[] { null, null }, moveOn: true);

        Assert.Equal(new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex }, commands);
    }

    private static async Task<GeneralCommandType[]> Play(int currentAudio, int?[] reportedSubtitles, bool moveOn = false, bool stoppedAtFirstCheck = false, string client = "Jellyfin Web")
    {
        var sessionManager = DispatchProxy.Create<ISessionManager, PlaybackAudioTests.RecordingSessionManager>();
        var session = new SessionInfo(sessionManager, NullLogger.Instance)
        {
            Id = "session",
            Client = client,
            NowPlayingItem = new BaseItemDto { Id = Item },
        };
        session.PlayState.AudioStreamIndex = currentAudio;

        // The first two waits come before the commands, the others before each check.
        var waits = 0;
        var handler = new PlaybackStartHandler(sessionManager, null!, new FakeLocalizationManager(), NullLogger<PlaybackStartHandler>.Instance)
        {
            Wait = _ =>
            {
                var check = waits++ - 2;
                if (check >= 0)
                {
                    session.PlayState.SubtitleStreamIndex = reportedSubtitles[check];
                    if (stoppedAtFirstCheck)
                    {
                        session.NowPlayingItem = check == 0 ? null : new BaseItemDto { Id = Item };
                    }

                    if (moveOn)
                    {
                        session.NowPlayingItem = new BaseItemDto { Id = Guid.NewGuid() };
                    }
                }

                return Task.CompletedTask;
            },
        };

        var plan = new TrackSelectionPlan(2, "eng", null, SubtitleAction.Select, 3);
        await handler.ApplyPlanAsync(plan, new UserLanguagePreference(), session, Item, null, null);

        return ((PlaybackAudioTests.RecordingSessionManager)sessionManager).Commands.Select(c => c.Command.Name).ToArray();
    }
}
