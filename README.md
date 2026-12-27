# Jellyfin Language Failover

[![Build](https://github.com/Hightmar/jellyfin-langage-failover/actions/workflows/build.yml/badge.svg?branch=develop)](https://github.com/Hightmar/jellyfin-langage-failover/actions/workflows/build.yml)
[![Release](https://github.com/Hightmar/jellyfin-langage-failover/actions/workflows/release.yml/badge.svg)](https://github.com/Hightmar/jellyfin-langage-failover/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/Hightmar/jellyfin-langage-failover?color=blue)](https://github.com/Hightmar/jellyfin-langage-failover/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/Hightmar/jellyfin-langage-failover/total?color=green)](https://github.com/Hightmar/jellyfin-langage-failover/releases)
[![Jellyfin](https://img.shields.io/badge/jellyfin-10.11.x-purple?logo=jellyfin)](https://jellyfin.org)
[![Jellyfin](https://img.shields.io/badge/jellyfin-12.x-orange?logo=jellyfin)](https://jellyfin.org)
[![License](https://img.shields.io/github/license/Hightmar/jellyfin-langage-failover)](LICENSE)

A Jellyfin plugin that provides per-user audio and subtitle language selection with priority-based fallback and per-series overrides.

Jellyfin only supports a single default audio/subtitle language per user. This plugin adds ordered language priority lists, so the best available track is automatically selected on every playback start — including when binge-watching episodes on TV apps that don't preserve manual selections.

## Features

- **Ordered language priorities** — Define a ranked list of preferred languages for audio and subtitles (e.g., Audio: Chinese > Korean > Japanese > English > French). The first available match wins. Reorder by drag-and-drop or with the up/down arrows. The two lists are independent and both matter: the audio list only picks audio tracks, the subtitle list only picks subtitle tracks, and a list left empty means that kind of track is left alone.
- **Prefer original audio (VO)** — Optional toggle that plays the version a title was made in, whatever language that is, over the priority list — and even when that language is not on the list at all, which is something an ordered list of languages cannot express. The original track is recognised from the container's `original` disposition, or from a title saying *Original* / *VO* / *Version Originale*; when neither is present — a release with a dozen untitled dubs — it falls back to the original language in the item's own metadata, inherited from the series for an episode.
- **Smart subtitle behavior** — Subtitles are enabled only when they would add something. If the selected audio is in a language you rank at least as highly as the best subtitle track available, subtitles are turned off. With subtitles ranked *English > French* and French audio, English subtitles are still selected — English is your first choice, so it wins; if the file has no English subtitles, subtitles are turned off instead.
- **Forced subtitles when audio matches your language** — Optional toggle: instead of disabling subtitles when audio is already in your language, keep forced subtitles on to translate foreign dialog or signage.
- **Forced subtitle fallback** — Prefers complete (non-forced) subtitles, but falls back to forced subtitles when they're the only option available. Forced tracks are recognised from both the container forced flag **and** the track title (e.g. *Forced*, *Forcé*, *Forzado*, or an anime signs track however it is named — *Signs*, *Signs Only*, *Signs & Songs*, *S&S*), so a forced track stays correctly classified even when the media file leaves the forced flag unset — while titles such as *Non-Forced* are never misread as forced.
- **Commentary tracks skipped** — Audio and subtitle tracks titled as commentary are never picked, unless the file has nothing else.
- **Per-series overrides** — Override language preferences for specific series. An audio override also wins over *Prefer original audio*, which then only applies when the file has none of the listed languages. For example, keep your global preferences but force a specific anime to always play with its original audio.
- **Per-user configuration** — Each user has independent language preferences and series overrides.
- **Works with all clients** — Web, Android, iOS, TV apps, Kodi — commands are sent via WebSocket so any client that supports `GeneralCommand` will respond.
- **Automatic per-episode** — No need to manually re-select tracks between episodes. The plugin fires on every `PlaybackStart` event.

## How It Works

1. When playback starts, the plugin intercepts the `PlaybackStart` event
2. It looks up the user's configured language priorities
3. If the item is a TV episode, it checks for series-specific overrides
4. It analyzes all available audio/subtitle streams on the media file
5. **Audio selection**: a series override with audio languages comes first. Otherwise, if "Prefer original audio" is on and the original version can be identified (container flag, Original/VO title, or the item's original language from its metadata), it wins; otherwise the highest-priority language match wins (surround preferred over stereo within the same language)
6. **Subtitle selection**: the audio language is compared against your subtitle priority list. If the audio ranks at least as highly as the best subtitle language actually present on the file, subtitles are disabled — or switched to forced, when "Show forced subtitles when audio matches" is on. Otherwise the best subtitle track in your priority order is selected
7. It sends `SetAudioStreamIndex` / `SetSubtitleStreamIndex` commands to the client. If changing the audio made the client drop the subtitles, it sends the subtitle command again

> **Forced vs. complete detection.** Many files do not set the container's forced disposition flag and only mark forced tracks in the stream title. The plugin therefore treats a subtitle as *forced* when either the forced flag is set or the title (or composed display title) contains a forced keyword (`forced`, `forcé/forcée/forcés`, `forzado`, `forzato`, `erzwungen`), while explicitly ignoring negations like *non-forced* / *non forcé*. Anime *Signs & Songs* tracks count as forced too — `Signs & Songs`, `Signs and Songs`, `Signs/Songs`, `Songs & Signs`, `S&S`, `S+S` or `SnS` — unless the title also says `full`, `dialogue` or `complete`, which is how fansub groups label their complete track (*Dialogue + Signs & Songs*). So an English dub gets its Signs & Songs track to translate on-screen Japanese text, and Japanese audio gets the complete track rather than whichever came first. A track that is genuinely forced but carries neither the flag nor any keyword cannot be distinguished — fix its metadata at the source (e.g. `mkvpropedit --edit track:sN --set flag-forced=1`).

There is a brief moment (~1-2 seconds) with the default tracks before the plugin's selection takes effect. This is inherent to the plugin architecture — Jellyfin does not provide a hook to intercept track selection before playback begins.

## Installation

### Via Jellyfin Plugin Repository (recommended)

1. In Jellyfin, go to **Dashboard > Plugins > Repositories**
2. Click **+** to add a new repository
3. Enter:
   - **Repository Name**: `Language Failover`
   - **Repository URL**: `https://raw.githubusercontent.com/Hightmar/jellyfin-langage-failover/main/manifest.json`
4. Click **Save**
5. Go to **Dashboard > Plugins > Catalog**
6. Find **Language Failover** under "General"
7. Click **Install** and select the latest version
8. Restart Jellyfin

Future updates will appear automatically in the catalog.

### Manual Installation from Release

1. Download the latest `language-failover_*.zip` from the [Releases page](https://github.com/Hightmar/jellyfin-langage-failover/releases)
2. Extract to your Jellyfin plugins directory:
   - **Linux**: `/var/lib/jellyfin/plugins/LanguageFailover/`
   - **Windows**: `%LOCALAPPDATA%\jellyfin\plugins\LanguageFailover\`
   - **Docker**: `/config/plugins/LanguageFailover/`
3. The folder should contain:
   - `Jellyfin.Plugin.LanguageFailover.dll`
   - `meta.json`
   - `jellyfin_langage_failover_cover.jpg` (optional — the plugin's image in *My Plugins*)
4. Restart Jellyfin

### From Source

```bash
git clone https://github.com/Hightmar/jellyfin-langage-failover.git
cd jellyfin-langage-failover
dotnet build Jellyfin.Plugin.LanguageFailover.sln --configuration Release
dotnet test  Jellyfin.Plugin.LanguageFailover.sln --configuration Release
```

Copy `bin/Release/net10.0/Jellyfin.Plugin.LanguageFailover.dll` and `Jellyfin.Plugin.LanguageFailover/meta.json` to the plugin directory, then restart Jellyfin.

The browser-side tests for the admin page live in `web-tests/` and run separately:

```bash
cd web-tests && npm ci && npm test
```

## Configuration

Navigate to **Dashboard > Plugins > Language Failover**.

### Global Preferences

1. **Select a user** from the dropdown
2. **Enable/disable** Language Failover for that user
3. **Audio Language Priority** — Add languages and reorder them by drag-and-drop (or with the up/down arrows). The first available match in the media file wins. Among streams of the same language, surround sound (5.1/7.1) is preferred over stereo.
4. **Subtitle Language Priority** — Same principle. Subtitles are only activated when they beat the audio: if the audio language ranks at least as highly in this list as the best subtitle track the file actually has, subtitles stay off.
5. **Prefer non-forced subtitles** — When checked, complete subtitles are preferred over forced (signs/songs only) subtitles, even when the forced ones are in a higher-ranked language — anime *Signs & Songs* / *S&S* tracks included. If only forced subtitles are available, they will still be selected as a fallback. Forced tracks are detected from the container flag as well as the track title, so this works even when the file's forced flag is missing.
6. **Prefer original audio (VO)** — When checked, the original version beats the priority list, even in a language that is not on it. It is found from the container's original flag, then a title saying Original / VO / Version Originale, then the original language in the item's metadata. Falls back to the priority list if none of these finds a track.
7. **Show forced subtitles when audio matches your language** — When checked, instead of disabling subtitles in the case where audio already matches one of your subtitle languages, the plugin selects a forced subtitle track in that language if one exists. Useful for translating foreign dialog or on-screen text in an otherwise native-language film, and for keeping the *Signs & Songs* / *S&S* track on a dubbed anime.
8. **Save**

### Series Overrides

Below the global preferences, you can add per-series overrides:

1. **Search** for a series by name in the search box (it searches the selected user's libraries)
2. **Click** on the series in the results to add it
3. **Configure** audio and/or subtitle languages specifically for that series
4. Leave a field empty to fall back to the global preferences for that field

**Example use case**: Your global audio priority is `Chinese > Korean > Japanese > English > French`, but for a specific French-dubbed anime you want `French` audio only — add a series override with Audio set to `French`.

## Supported Languages

The configuration page loads the full language list from Jellyfin's localization API at runtime, so every language your server recognises is selectable.

The plugin uses ISO 639 language matching with cross-format support (ISO 639-1 two-letter codes like `fr` match ISO 639-2 three-letter codes like `fra`/`fre`), so it works regardless of how your media files are tagged.

## Requirements

- Jellyfin Server **12.x**
- .NET 10.0 SDK (for building from source only)

### Still on Jellyfin 10.11?

Stay on plugin version **1.2.0.1**. Jellyfin 12.0 moved the server to .NET 10 and
broke the plugin ABI, so 1.3.0.0 and later cannot load on a 10.11 server.

Nothing is required of you: the catalogue filters versions by `targetAbi`, so a 10.11
server never sees 1.3.0.0 and will not offer or install it. An existing 1.2.0.1
installation keeps working untouched. The 10.11 line is no longer maintained — it
receives no further fixes, and upgrading the server is the way to get new ones.

## Troubleshooting

### The plugin doesn't change tracks

- **Check that both language lists are filled in.** The audio list and the subtitle list are independent: the audio list only ever picks an audio track, the subtitle list only ever picks a subtitle track. A subtitle list left empty means the plugin never touches subtitles, no matter what the audio list says. This is the most common cause by a wide margin.
- Verify the user has preferences configured and the plugin is enabled for that user
- Verify the plugin is loaded: check Jellyfin logs for `Loaded plugin: Language Failover`
- **Restart the client.** A client that was already open when the plugin was installed or updated can keep running without it, and the symptom is simply that nothing ever changes. Closing and reopening the app fixes it.
- Each playback the plugin acts on logs one line, e.g. `Language Failover: 'Title': audio #2 (jpn), subtitles off`. No line means it changed nothing.
- Enable debug logging in Jellyfin (`Logging:LogLevel:Jellyfin.Plugin.LanguageFailover` = `Debug`) to see detailed selection info

### Subtitles stay forced instead of switching to the complete track

- The plugin classifies a subtitle as forced when the container forced flag is set **or** the track title contains a forced keyword (`forced`, `forcé`, `forzado`, `Signs & Songs`, `S&S`, …). Make sure your complete track's title is not accidentally labelled with one of these words.
- If a track is genuinely forced but carries neither the forced flag nor any keyword in its title, it is indistinguishable from a complete track — set the flag at the source, e.g. `mkvpropedit file.mkv --edit track:s2 --set flag-forced=1`.
- Enable debug logging and check the `Setting subtitle stream to index N` line to confirm which track was selected.

### Subtitles are dropped mid-episode, e.g. after skipping an intro

Check the user's **Subtitle mode** in their Jellyfin user settings (not this plugin's page). If it is set to **Only forced**, Jellyfin re-picks the subtitle track by itself every time the stream is renegotiated — after a seek, or when a plugin such as Intro Skipper jumps ahead — and in that mode it accepts only a track carrying the forced flag *inside the file*. A track named `Forced` or `Signs` without that flag is rejected, so the track this plugin chose is discarded and subtitles go off.

Left at its default, Jellyfin instead restores the selection it remembers for that episode, which is the one this plugin made. So the fix is to leave **Subtitle mode** alone and let the plugin decide.

### Two tracks with the same name, and the wrong one is picked

If a file carries two subtitle tracks with identical titles, the same language and no forced flag to tell them apart, nothing distinguishes them — the plugin takes the first. There is no fix in the plugin; the tracks have to be told apart at the source, by titling them differently or by setting the forced flag on the one that deserves it.

### Tracks change but revert immediately

Some clients may override the plugin's selection with their own defaults. The plugin sends commands after a short delay to mitigate this, but some clients may not support `GeneralCommand` for stream switching.

### Series override not working

- Make sure you clicked **Save** after adding the override and configuring its languages
- The override only applies to **episodes** of the series, not movies
- Check the logs with debug level to verify the series ID matches

## Releasing (maintainers)

Releases are automated via GitHub Actions. Push an annotated tag whose message is the changelog:

```bash
git tag -a v1.4.0.1 -F release-notes.md --cleanup=verbatim
git push origin v1.4.0.1
```

The workflow will:
1. Check the tag (four numeric segments, on `main`, annotated)
2. Run both test suites
3. Package the DLL, meta.json and image as `language-failover_<version>.zip`
4. Create a GitHub Release with the ZIP and a build provenance attestation
5. Update `manifest.json` and `meta.json` on `main` and commit them back

Users subscribed to the repository will see the new version in their Jellyfin plugin catalog.

Version numbers must follow the format `major.minor.patch.build` (four segments, as required by Jellyfin).

To check that a ZIP was built by this repository's release workflow:

```bash
gh attestation verify language-failover_1.4.0.1.zip --repo Hightmar/jellyfin-langage-failover
```

## License

This plugin is provided as-is under the MIT License.
