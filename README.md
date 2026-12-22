<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./dark.png">
  <source media="(prefers-color-scheme: light)" srcset="./light.png">
  <img src="./light.png" alt="tag Dynamic Island for Windows">
</picture>

<p align="center">
  <a href="https://github.com/SyncronyGit/tagdynamic/releases">
    <img src="https://img.shields.io/github/downloads/SyncronyGit/tagdynamic/total?style=for-the-badge&label=Downloads" alt="Downloads">
  </a>
  <a href="https://github.com/SyncronyGit/tagdynamic/releases">
    <img src="https://img.shields.io/github/v/release/SyncronyGit/tagdynamic?style=for-the-badge&label=Releases" alt="Releases">
  </a>
</p>

## Using the island

Run `DynIsland.exe` on Windows 10 (build 19041 or later) or Windows 11. The island starts hidden. Press **Ctrl+Shift+D** or right-click the **tag** tray icon and choose **Show/Hide Island**. Hover to keep the island open. By default, it hides five seconds after the pointer leaves.

- Hover over the idle island to change the clock, weather, notifications, size and opacity. During playback, use the gear on the music card.
- Right-click the tray icon and choose **Timer** to start a countdown. The menu shows the remaining time and lets you pause, resume or cancel. Paused timers survive restarts. A running timer keeps its original deadline. If it expires while the app is closed, it clears silently on the next launch.
- **Start with Windows** controls the current user's startup entry. New installations leave it off. If you move the app, turn it off and back on to update the path.

## Settings and shortcuts

Open **Settings** from the tray or **All settings** from the hover menu. Click **Save** to apply dashboard edits. Quick switches in the island take effect immediately.

| Tab | What to try |
| --- | --- |
| General | Change the shortcut, popup duration or target display. Fullscreen detection hides the island when the foreground window covers that display. If a display disconnects, the island falls back to the primary display. |
| Appearance | Choose AMOLED, translucent Glass, Minimal or Windows Accent. Adjust the size, opacity and animation speed. Software rendering skips expensive effects. |
| Music | Play a song, then hover to see playback controls and an eight-band spectrum. The progress bar and hover glow can follow the cover colors. Scroll over the idle or music card to adjust volume in 2% steps. |
| Alerts | Toggle Bluetooth, power, microphone and Windows notification alerts. Low battery warnings appear at 20% and 10%. The MIC badge reflects active Windows capture sessions, including virtual inputs. |
| Weather | Pick a city or coordinates, units and refresh interval. |
| Focus | Set work and break lengths. Choose **Start focus session** from the tray for four work periods separated by three breaks. Starting a new timer replaces the current session. |
| Updates | Check the fork's latest published GitHub release. Automatic checks run at launch and daily. Downloads and installation are manual. |

### File shelf

Press the island shortcut, then drag files onto the pill. You can also open **File shelf** from the tray before dragging. Select files and drag them out to copy to a destination. The shelf remembers paths in memory until exit. **Remove** and **Clear shelf** leave the original files untouched. Moved or deleted files become unavailable.

### Audio and privacy

The visualizer analyzes mixed system playback using WASAPI loopback only while the music card is visible and playing. Samples stay in memory. The microphone indicator reads session state without opening a microphone stream. Device support depends on the Windows driver and Bluetooth services. The island's volume display coexists with the Windows volume overlay.

Synced lyrics are off by default. Enabling them sends the media session's artist and title to [LRCLIB](https://lrclib.net/) when tracks change. A synchronized line appears when a matching timed track is available. Accuracy depends on the player's timeline. Turn lyrics off to cancel a pending request.

Settings live in `%APPDATA%\DynIsland\settings.json`. Weather uses IP-based approximate location via ip-api.com over HTTP by default, then requests the forecast from [Open-Meteo](https://open-meteo.com/). Switching weather off cancels lookups. Switching notifications off stops the Windows notification watchers. The timer alarm works independently of those watchers.

## Build and test

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), then run

```sh
dotnet build DynIsland.csproj -c Release
dotnet test tests/DynIsland.Tests.csproj -c Release
```

The timer, weather, lyrics, spectrum and version tests also run on Linux. The WPF interface requires Windows. To create a portable x64 Windows folder with the runtime included, run

```sh
dotnet publish DynIsland.csproj -c Release -r win-x64 --self-contained true
```

Keep the files in the `publish` directory together and launch `DynIsland.exe`.

## Performance in 1.1.1

The clock sleeps when the island and tray menu are hidden. A running timer wakes at its deadline and rechecks on resume or system clock changes. A paused timer needs no ticks. The notification scanner releases its UI Automation hooks while hidden. Microphone detection uses Core Audio session events and a periodic check for missed changes. The media service listens for track changes and checks every 30 seconds without a player, every 15 seconds while paused and every 3 seconds during playback.

The following measurements compare commit `485d740` to 1.1.1 on Linux x64 with .NET SDK 10.0.405. Each number is the median of three runs of the Release benchmark. It warms up each workload, measures nine batches per run and counts managed allocations on the benchmark thread. The audio input contains 48,000 synthetic mono samples. The lyric input contains 120 generated lines.

| Workload | 1.1.0 | 1.1.1 |
| --- | ---: | ---: |
| Analyze one second of audio | 1,114 µs | 551 µs |
| Parse one set of timed lyrics | 149 µs | 31 µs |
| Allocations per lyric parse | 138,520 bytes | 10,952 bytes |

Run the benchmarks with `dotnet run --project tests/bench/Bench.csproj -c Release`. To compare another checkout, add `-p:SourceRootPath=/absolute/path/to/checkout` and rebuild. These measurements cover only spectrum analysis and lyric parsing. Windows CPU usage, working set and frame timing depend on the hardware and active services.

### Checking on Windows

Compare both builds separately using the same settings and audio device. After a minute of warm-up, record CPU time and working set in Task Manager for a minute with the island hidden, then repeat with the music card open. Check pause, resume, seeking, volume, switching audio devices, microphone use, a hidden timer and waking from sleep. An idle player and a playing track exercise different paths.
