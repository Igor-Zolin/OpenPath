using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;

namespace OpenPath.Core;

public static class AmneziaWgTunnel
{
    public static async Task<int> RunAsync(AmneziaWgConfig profile, System.Reflection.Assembly bundle,
        Action ready, CancellationToken cancellation)
    {
        if (!TunnelSession.IsWindowsAdministrator()) throw new InvalidOperationException("AmneziaWG requires administrator privileges.");
        using var lease = new SessionRegistry().Acquire();
        cancellation.ThrowIfCancellationRequested();
        var name = "OpenPath-" + Guid.NewGuid().ToString("N")[..16];
        var serviceName = "AmneziaWGTunnel$" + name;
        var directory = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), name));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.Create(security);
        var path = Path.Combine(directory.FullName, name + ".conf");
        var created = false;
        try
        {
            var extractions = new[] { "OpenPath.AwgService.exe", "wintun.dll", "OpenPath.AwgService-LICENSE.txt" }
                .Select(async file =>
                {
                    using var resource = bundle.GetManifestResourceStream("OpenPath.Awg." + file)
                        ?? throw new InvalidDataException($"Missing embedded AmneziaWG component: {file}");
                    await using var output = new FileStream(Path.Combine(directory.FullName, file), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await resource.CopyToAsync(output, cancellation);
                });
            await Task.WhenAll(extractions.Append(File.WriteAllTextAsync(path, profile.Config, cancellation)));
            var engine = Path.Combine(directory.FullName, "OpenPath.AwgService.exe");
            await ConfigureServiceAsync("create", serviceName, "binPath=", $"\"{engine}\" \"{path}\"",
                "start=", "demand", "depend=", "Nsi/TcpIp");
            created = true;
            await ConfigureServiceAsync("sidtype", serviceName, "unrestricted");
            using var service = new ServiceController(serviceName);
            using var lifetime = new WindowsJobObject();
            Process? worker = null;
            using var control = service.ServiceHandle;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                service.Start();
                var startup = Stopwatch.StartNew();
                while (true)
                {
                    service.Refresh();
                    if (service.Status == ServiceControllerStatus.Running) break;
                    if (service.Status == ServiceControllerStatus.Stopped)
                        throw new InvalidOperationException("AmneziaWG stopped during startup. Check the tunnel configuration and AmneziaWG log.");
                    if (startup.Elapsed >= TimeSpan.FromSeconds(25)) throw new System.TimeoutException("AmneziaWG startup timed out.");
                    await Task.Delay(200, cancellation);
                }
                if (!QueryServiceStatusEx(control, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                worker = Process.GetProcessById(status.ProcessId);
                lifetime.Add(worker);
                // SCM retains the service until it stops and outstanding handles close.
                await ConfigureServiceAsync("delete", serviceName);
                created = false;
                File.Delete(path);
                cancellation.ThrowIfCancellationRequested();
                ready();
                await worker.WaitForExitAsync(cancellation);
                return worker.ExitCode;
            }
            finally
            {
                try
                {
                    if (!ControlService(control, 1, out _) && Marshal.GetLastWin32Error() != 1062)
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (worker is not null) await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                }
                finally { worker?.Dispose(); }
            }
        }
        finally
        {
            try
            {
                if (created) await ConfigureServiceAsync("delete", serviceName);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }

    private static async Task ConfigureServiceAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not open Windows Service Control Manager.");
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new Win32Exception(process.ExitCode);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int Type, State, Controls, ExitCode, SpecificExitCode, Checkpoint, WaitHint, ProcessId, Flags;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(SafeHandle handle, int control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(SafeHandle handle, int level, out ServiceStatus status, int size, out int needed);
}
