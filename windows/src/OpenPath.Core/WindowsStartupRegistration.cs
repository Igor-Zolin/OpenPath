using Microsoft.Win32;

namespace OpenPath.Core;

/// <summary>
/// Per-user Windows sign-in registration backed by the current-user Run key.
/// The registered command quotes the executable path and appends <see cref="StartupArgument"/>
/// so a sign-in launch is distinguishable from an ordinary launch.
/// </summary>
public static class WindowsStartupRegistration
{
    public const string StartupArgument = "--startup";
    public const string ValueName = "OpenPath";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string BuildStartupCommand(string executablePath) =>
        $"\"{executablePath}\" {StartupArgument}";

    public static bool IsEnabled(string executablePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key is not null && IsRegistered(key, ValueName, executablePath);
    }

    public static void SetEnabled(bool enabled, string executablePath)
    {
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            Register(key, ValueName, executablePath);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is not null)
            {
                Unregister(key, ValueName);
            }
        }
    }

    internal static bool IsRegistered(RegistryKey runKey, string valueName, string executablePath) =>
        runKey.GetValue(valueName) is string command &&
        string.Equals(command.Trim(), BuildStartupCommand(executablePath), StringComparison.OrdinalIgnoreCase);

    internal static void Register(RegistryKey runKey, string valueName, string executablePath) =>
        runKey.SetValue(valueName, BuildStartupCommand(executablePath), RegistryValueKind.String);

    internal static void Unregister(RegistryKey runKey, string valueName) =>
        runKey.DeleteValue(valueName, throwOnMissingValue: false);
}
