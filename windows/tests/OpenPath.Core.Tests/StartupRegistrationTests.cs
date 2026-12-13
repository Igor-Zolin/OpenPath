using Microsoft.Win32;
using OpenPath.Core;

internal static class StartupRegistrationTests
{
    public static void Run()
    {
        CheckCommandLine();
        CheckRegistrationCycle();
    }

    private static void CheckCommandLine()
    {
        var command = WindowsStartupRegistration.BuildStartupCommand(@"C:\Program Files\OpenPath\OpenPath.exe");
        Assert(command == "\"C:\\Program Files\\OpenPath\\OpenPath.exe\" --startup",
            "Startup command must quote the executable path and append the startup argument.");
        Console.WriteLine("PASS: startup command line quotes the executable path and adds the startup argument");
    }

    private static void CheckRegistrationCycle()
    {
        var keyPath = @"Software\OpenPathTests-" + Guid.NewGuid().ToString("N");
        const string valueName = "OpenPathTest";
        var executable = @"C:\Apps\OpenPath\OpenPath.exe";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(keyPath);
            Assert(!WindowsStartupRegistration.IsRegistered(key, valueName, executable),
                "An empty key must not count as registered.");

            WindowsStartupRegistration.Register(key, valueName, executable);
            Assert(key.GetValue(valueName) as string == WindowsStartupRegistration.BuildStartupCommand(executable),
                "Registration must write the quoted command line.");
            Assert(WindowsStartupRegistration.IsRegistered(key, valueName, executable),
                "A freshly written entry must be detected.");

            WindowsStartupRegistration.Register(key, valueName, executable);
            Assert(key.GetValue(valueName) as string == WindowsStartupRegistration.BuildStartupCommand(executable),
                "Re-registration must be idempotent.");

            Assert(!WindowsStartupRegistration.IsRegistered(key, valueName, @"C:\Other\OpenPath.exe"),
                "An entry for a different executable path must not count as registered.");

            key.SetValue(valueName, $"\"{executable}\"", RegistryValueKind.String);
            Assert(!WindowsStartupRegistration.IsRegistered(key, valueName, executable),
                "An entry without the startup argument must not count as registered.");

            WindowsStartupRegistration.Unregister(key, valueName);
            Assert(key.GetValue(valueName) is null, "Unregistration must delete the value.");
            WindowsStartupRegistration.Unregister(key, valueName);
            Console.WriteLine(
                "PASS: startup registration writes, detects, and removes the entry without touching the real Run key");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKey(keyPath, throwOnMissingSubKey: false);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
