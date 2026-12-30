using System.IO;
using Microsoft.Win32;

namespace IslandOne;

public readonly record struct CallInfo(string AppName, string[] Processes, DateTime StartedLocal, bool IsBrowser);

/// <summary>
/// Finds out whether a meeting app (Zoom, Teams, ...) is using the microphone right now.
/// Windows keeps a per-app record of microphone use for its privacy settings page
/// (Settings > Privacy > Microphone); this reads that record. It needs no special permission and
/// never touches audio: it only learns WHICH app has the mic open and since when.
/// </summary>
public sealed class CallDetector
{
    private const string MicKey =
        @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    private sealed record KnownApp(string[] Needles, string Display, string[] Processes, bool Browser = false);

    // Only apps listed here count as a "call", so recorders, dictation or games never trigger the island.
    private static readonly KnownApp[] Known =
    {
        new(new[] { "zoom" }, "Zoom", new[] { "Zoom" }),
        new(new[] { "teams" }, "Teams", new[] { "ms-teams", "Teams", "msteams" }),
        new(new[] { "skype", "lync" }, "Skype", new[] { "Skype", "lync" }),
        new(new[] { "discord" }, "Discord", new[] { "Discord" }),
        new(new[] { "slack" }, "Slack", new[] { "slack" }),
        new(new[] { "webex", "ciscocollabhost", "atmgr" }, "Webex", new[] { "CiscoCollabHost", "webex", "atmgr" }),
        new(new[] { "whatsapp" }, "WhatsApp", new[] { "WhatsApp", "WhatsApp.Root" }),
        new(new[] { "telegram" }, "Telegram", new[] { "Telegram" }),

        // Google Meet and other web meetings run inside the browser
        new(new[] { "chrome" }, "Chrome", new[] { "chrome" }, Browser: true),
        new(new[] { "msedge" }, "Edge", new[] { "msedge" }, Browser: true),
        new(new[] { "firefox" }, "Firefox", new[] { "firefox" }, Browser: true),
        new(new[] { "brave" }, "Brave", new[] { "brave" }, Browser: true),
        new(new[] { "opera" }, "Opera", new[] { "opera" }, Browser: true),
        new(new[] { "vivaldi" }, "Vivaldi", new[] { "vivaldi" }, Browser: true),
    };

    /// <summary>The call app that has the microphone open right now, or null.</summary>
    public CallInfo? Detect()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(MicKey);
            if (root == null) return null;

            var found = new List<CallInfo>();

            foreach (var name in root.GetSubKeyNames())
            {
                if (name == "NonPackaged") continue;
                if (Read(root, name, packaged: true) is CallInfo info) found.Add(info);
            }

            using var nonPackaged = root.OpenSubKey("NonPackaged");
            if (nonPackaged != null)
            {
                foreach (var name in nonPackaged.GetSubKeyNames())
                    if (Read(nonPackaged, name, packaged: false) is CallInfo info) found.Add(info);
            }

            // a real meeting app beats a browser; otherwise the one that started first
            return found
                .OrderBy(c => c.IsBrowser)
                .ThenBy(c => c.StartedLocal)
                .Select(c => (CallInfo?)c)
                .FirstOrDefault();
        }
        catch
        {
            return null; // registry blocked by policy: calls are simply not detected
        }
    }

    private static CallInfo? Read(RegistryKey parent, string keyName, bool packaged)
    {
        using var key = parent.OpenSubKey(keyName);
        if (key == null) return null;

        // Windows writes these as 64-bit file times. "Stop" is 0 (or older than "Start") while the mic is open.
        if (key.GetValue("LastUsedTimeStart") is not long start || start <= 0) return null;
        long stop = key.GetValue("LastUsedTimeStop") is long s ? s : 0;
        if (stop >= start) return null;

        string baseName = BaseName(keyName, packaged);
        var app = Known.FirstOrDefault(k => k.Needles.Any(n => baseName.Contains(n, StringComparison.Ordinal)));
        if (app == null) return null;

        DateTime started;
        try { started = DateTime.FromFileTime(start); }
        catch { started = DateTime.Now; }

        return new CallInfo(app.Display, app.Processes, started, app.Browser);
    }

    /// <summary>
    /// Non-store apps are stored by path with # instead of \ ("C:#Program Files#Zoom#bin#Zoom.exe");
    /// store apps by package name ("MSTeams_8wekyb3d8bbwe").
    /// </summary>
    private static string BaseName(string keyName, bool packaged)
    {
        if (!packaged)
        {
            int i = keyName.LastIndexOf('#');
            string file = i >= 0 ? keyName[(i + 1)..] : keyName;
            return Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        }

        int underscore = keyName.IndexOf('_');
        return (underscore > 0 ? keyName[..underscore] : keyName).ToLowerInvariant();
    }
}
