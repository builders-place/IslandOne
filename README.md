# Island One

A floating "island" for your Windows PC. It sits at the top-centre of the screen like the iPhone's
Dynamic Island, takes on the colour of your album art like Origin Island, and shows "live activities"
in a left slot and a right slot, the way the phone islands in the reference screenshots do.

## What it shows

| State | When | What you see |
|---|---|---|
| Idle | nothing going on | small black pill with the time |
| Compact | something is live | left slot + right slot, see the table below |
| Expanded | click the pill, or a song changes, or a timer ends | tabs along the bottom: **Music**, **Call** (only during a call), **Timer**, **System**, plus a settings gear |
| Drop | you drag a file toward the top of the screen | drop zone, then To Desktop, Convert, Copy path |

Live activities in the compact pill (if two are live at once, the first in this list wins):

| Activity | Left slot | Right slot |
|---|---|---|
| Meeting call (Zoom, Teams, ...) | green phone icon and call time, e.g. `0:14` | green waveform that follows your microphone |
| Charging card (plug in, unplug, full, low battery) | label, e.g. "Charging" | battery % and a battery icon |
| Timer or stopwatch | orange clock icon | time left (or elapsed), orange |
| Music | album art | waveform that moves with the real sound from your speakers |

Click the pill to open it. Click the strip along the top of the open island to close it. Right-click for Settings or Quit.

### Music card
Laid out like the Spotify island: album art, title and artist, a small live waveform in the corner, elapsed time on
the left of the progress bar and time remaining (`-2:40`) on the right, then previous, a big white play/pause
circle, and next. It works with anything that shows up in the Windows media controls (Spotify, YouTube in a
browser, VLC, Apple Music, most players). There is no heart button because Windows gives other apps no way to
"like" a track.

### Meeting calls (Zoom, Teams and more)
Windows keeps a record of which app is using the microphone (the same list as Settings, Privacy, Microphone).
Island One reads that list every two seconds. When Zoom, Teams, Skype, Discord, Slack, Webex, WhatsApp or Telegram
has the mic open, the island shows a call. A browser using the mic (Google Meet, for example) is shown as
"Microphone in use". Nothing else triggers it, so recorders, dictation and games are ignored.

- Compact pill: green phone, running call time, green waveform that moves with your voice.
- Call tab: app name, call time, live microphone level, **Mute mic** and **Open app** buttons.
- **Mute mic** mutes your microphone for the whole system (the same switch as in Windows sound settings), so it
  works for any app, but the meeting app's own mute button will not light up. Island One unmutes again when the call
  ends if it was the one that muted you.
- **Open app** brings the meeting window to the front. If the app is only in the system tray, there is no window to show.
- There is no End call button. Windows gives no safe way to hang up another app's call.
- Some apps let go of the mic for a moment when you mute, so a call only disappears after about ten seconds without it.
- Island One only ever learns which app has the mic open. It never listens to or records audio.
- Turn it off in Settings if you do not want it.

### Timer tab
Switch between **Timer** and **Stopwatch**. Timer has 1, 5, 10 and 25 minute presets that start right away.
While it runs it stays on the island, and when it finishes the island opens, glows orange and plays a sound.

### System tab (live, updates every second while it is open)
- **CPU ring:** usage % and current clock speed in GHz
- **GPU ring:** 3D engine load % (Intel, AMD and NVIDIA on Windows 10 1709 or newer)
- **Memory**, **Battery** and **Uptime**
- **Fan** and **temperatures**: optional add-on, see below

## Settings (gear on the open island, or right-click, Settings)

- **Start with Windows**
- **File drop zone** on or off (turn it off if it opens when you drag windows or tabs)
- **Charging and battery alerts** on or off
- **Meeting calls** on or off
- **Hardware sensors** (optional add-on)

### Hardware sensors: an optional add-on

Island One needs no special permission to run. CPU and GPU temperature and fan speed are the one thing that does,
so they are off by default and live behind a switch in Settings.

- Turn the switch on: Island One explains why it needs permission, then restarts and Windows shows its own prompt.
  Choose No and nothing changes; the switch goes back off.
- If you start Island One normally while the add-on is on (for example at login), it keeps working with
  everything else, and the System tab shows a small "click to restart as administrator" hint.
- Turn the switch off and the sensor library is closed again.
- Temperatures come from the LibreHardwareMonitor library. Some laptops do not expose a fan or CPU sensor at all.
  Those show "not detected" or stay empty even with permission.

## Run it

1. Install the **.NET 8 SDK**: https://dotnet.microsoft.com/download/dotnet/8.0 (Windows 10 1809 or newer, Windows 11 recommended).
2. In this folder:

```
dotnet run
```

The first build downloads three NuGet packages (PerformanceCounter, LibreHardwareMonitorLib, NAudio.Wasapi), so it needs internet once.

To make a standalone exe you can keep:

```
dotnet publish -c Release -r win-x64 --self-contained false
```

The exe ends up in `bin/Release/net8.0-windows10.0.19041.0/win-x64/publish/`.

## Notes and known limits

- Music controls work with any app that registers with Windows media controls (Spotify, browsers, VLC, most players).
- The waveform follows the overall sound level of your speakers, not just the music app.
- Windows has no global "a file is being dragged" signal. Island One opens the drop zone when you hold the
  left mouse button, move it a little, and linger near the top-centre of the screen. Dragging browser tabs or
  windows there can open it too; it closes again by itself.
- Convert turns PNG into JPG and other common image types (JPG, BMP, GIF, TIFF) into PNG, saved next to the original.
- Dropping folders is not supported yet.
- Uses the primary monitor only.
- Settings are stored in `%AppData%\IslandOne\settings.json`.

## Ideas for next versions

- Notification cards (Windows restricts reading other apps' notifications, so this needs a setup step)
- Camera-in-use indicator
- GPU clock speed and VRAM use
- Volume and brightness pop-ups
- Share a held file to a phone on the same network
- Tray icon, multi-monitor support, themes

## License & Support

- **License**: Free for personal, educational, and non-commercial sharing and updates with attribution. Commercial use, bundling, or monetization requires a separate royalty/commercial agreement—see [LICENSE](../LICENSE).
- **Sponsors & Donations**: Sponsorships and donations are always welcome to support development! (Add your GitHub Sponsors / Ko-fi / Buy Me a Coffee link here.)
