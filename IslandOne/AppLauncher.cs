using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using Microsoft.Win32;

namespace IslandOne;

/// <summary>Starting, restarting (with administrator permission) and run-at-login.</summary>
public static class AppLauncher
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "IslandOne";

    private static bool? _elevated;

    public static bool IsElevated => _elevated ??= CheckElevated();

    private static bool CheckElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The command that starts this app again (handles both IslandOne.exe and "dotnet run").</summary>
    private static (string Exe, string Args) LaunchCommand(string extraArgs)
    {
        string exe = Environment.ProcessPath ?? "";
        string args = extraArgs;

        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // started through the dotnet host: pass our dll along
            string dll = Environment.GetCommandLineArgs()[0];
            args = $"\"{dll}\" {extraArgs}".Trim();
        }
        return (exe, args);
    }

    /// <summary>
    /// Relaunches Island One with administrator permission (Windows shows its permission prompt).
    /// Returns false if the user said no, in which case nothing changes.
    /// </summary>
    public static bool TryRestartElevated()
    {
        try
        {
            var (exe, args) = LaunchCommand("--elevated");
            if (exe.Length == 0) return false;

            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
            return true;
        }
        catch
        {
            return false; // permission prompt declined, or launch failed
        }
    }

    public static bool GetRunAtStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) != null;
        }
        catch
        {
            return false;
        }
    }

    public static void SetRunAtStartup(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (enable)
            {
                var (exe, args) = LaunchCommand("");
                key.SetValue(RunValueName, $"\"{exe}\" {args}".Trim());
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // registry blocked by policy: the toggle simply has no effect
        }
    }
}
