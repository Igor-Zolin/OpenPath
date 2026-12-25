using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenPath.Core;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    private const int MaxConcurrentBackgroundJobs = 3;

    private CancellationTokenSource? pingCancellation;
    private Task? pingTask;
    private IReadOnlyList<ProfileItem>? pingQueue;
    private CancellationTokenSource? transitionCancellation;
    private Task? transitionTask;
    private bool transitioning => transitionCancellation is not null;
    private CancellationTokenSource? autoSelectCancellation;
    private bool autoSelecting;
    private readonly HashSet<string> fallbackExcluded = new(StringComparer.OrdinalIgnoreCase);
    private bool fallbackExhausted;

    private async Task ChangeConnectionAsync(bool connect)
    {
        if (!connect)
        {
            autoSelectCancellation?.Cancel();
            await TransitionConnectionAsync(null);
            return;
        }

        var target = profileRows.FirstOrDefault(item => item.IsActive);
        if (target is null)
        {
            UpdateConnectionControls();
            return;
        }

        if (profiles.AutoSelectServer && CanConnectProfile(target))
        {
            var chosen = await SelectServerAutomaticallyAsync(target);
            if (chosen is null)
            {
                UpdateConnectionControls();
                return;
            }

            target = chosen;
        }

        await TransitionConnectionAsync(target);
    }

    private bool CanConnectProfile(ProfileItem item) =>
        !transitioning && !busy && !closing && activeDialog is null &&
        item.CanStart && profileRows.Contains(item) && (connectionTask is null || !item.IsActive);

    private async Task TransitionConnectionAsync(ProfileItem? target, bool balanced = false, bool fromFallback = false)
    {
        if (transitioning || busy || closing || activeDialog is not null ||
            (target is not null && !CanConnectProfile(target)))
        {
            UpdateConnectionControls();
            return;
        }

        using var cancellation = new CancellationTokenSource();
        transitionCancellation = cancellation;
        UpdateConnectionControls();
        ProfileItem? failed = null;
        try
        {
            autoSelectCancellation?.Cancel();
            if (!fromFallback)
            {
                fallbackExcluded.Clear();
                fallbackExhausted = false;
            }

            transitionTask = SwitchConnectionAsync(target, cancellation.Token, balanced);
            await transitionTask;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (RoutingRulesException exception)
        {
            ReportError(exception);
        }
        catch (Exception exception)
        {
            ReportError(exception);
            failed = target;
        }
        finally
        {
            transitionCancellation = null;
            transitionTask = null;
            if (!closing)
            {
                UpdateConnectionControls();
            }

            if (failed is not null && !closing && profiles.FallbackEnabled)
            {
                var origin = connectionCancellation;
                DispatcherQueue.TryEnqueue(() => TriggerFallback(origin, failed));
            }
        }
    }

    private async Task SwitchConnectionAsync(ProfileItem? target, CancellationToken cancellation, bool balanced = false)
    {
        Func<CancellationToken, Task<int>>? run = null;
        var mode = profiles.Mode;
        WebProxy? healthProxy = null;
        AmneziaWgConfig? awg = null;
        if (target?.AmneziaKey is { } key)
        {
            awg = AmneziaWgConfig.Parse(ProfileStore.UnprotectPassword(key), target.Name);
            if (!Administrator) throw new InvalidOperationException(L("ElevationRequired"));
            run = token => AmneziaWgTunnel.RunAsync(awg, typeof(MainWindow).Assembly, () => DispatcherQueue.TryEnqueue(() =>
            {
                if (connectionCancellation?.Token != token || closing) return;
                amneziaReady = true;
                UpdateConnectionControls();
            }), token);
        }
        else if (target is not null)
        {
            var ssh = target.IsVless ? null : profiles.Ssh.Find(item => SameName(item.Name, target.Name));
            var vless = target.IsVless ? profiles.Vless.Find(item => SameName(item.Name, target.Name)) : null;
            if (balanced)
            {
                if (vless?.Subscription is null)
                {
                    throw new InvalidOperationException(L("MissingVlessProfile"));
                }

                (run, mode, healthProxy) = PrepareBalancedConnection(vless);
            }
            else
            {
                mode = vless is null ? sshMode : AvailableVlessMode(vless, vlessMode);
                if (target.IsActive)
                {
                    mode = profiles.Mode;
                }

                healthProxy = mode switch
                {
                    ConnectionMode.Socks => new WebProxy($"socks5://127.0.0.1:{ssh!.LocalPort}"),
                    ConnectionMode.SystemProxy => new WebProxy($"http://127.0.0.1:{vless!.SystemProxyPort}"),
                    _ => null
                };
                run = await PrepareConnectionAsync(mode, ssh, vless, profiles.TunnelSelectedOnly ? [] : profiles.DirectRules.ToArray(),
                    profiles.TlsFragmentation, vless is null ? null : BuildAdvancedRouting(mode == ConnectionMode.SingBoxTun), cancellation);
            }

            cancellation.ThrowIfCancellationRequested();
        }

        if (target is { IsVless: false } && RoutingRules.Any(rule => rule is { Enabled: true }))
        {
            logs.Enqueue(L("RoutingRulesNotApplied"));
        }

        connectionCancellation?.Cancel();
        await WaitForWorkAsync(connectionTask);
        cancellation.ThrowIfCancellationRequested();
        if (target is null || run is null)
        {
            return;
        }

        SelectProfile(target);
        amneziaConnection = awg?.Name;
        amneziaReady = false;
        profiles.Mode = mode;
        Save();
        if (!pinging)
        {
            Notice.IsOpen = false;
        }

        var lifetime = new CancellationTokenSource();
        connectionCancellation = lifetime;
        connectionTask = Task.Run(() => run(lifetime.Token), lifetime.Token);
        connectionHealthy = null;
        var monitor = MonitorConnectionAsync(healthProxy, lifetime);
        _ = ObserveConnectionAsync(connectionTask, lifetime, monitor);
        Refresh();
    }

    private async Task ObserveConnectionAsync(Task<int> running, CancellationTokenSource lifetime, Task monitor)
    {
        var failed = false;
        try
        {
            var exitCode = await running;
            if (!lifetime.IsCancellationRequested)
            {
                failed = true;
                LogConnectionFailure(string.Format(L("TunnelEnded"), exitCode));
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failed = true;
            ReportError(exception);
        }
        finally
        {
            var wasCurrent = ReferenceEquals(connectionTask, running);
            if (wasCurrent)
            {
                amneziaConnection = null;
                amneziaReady = false;
                connectionTask = null;
                connectionCancellation = null;
                if (!closing)
                {
                    UpdateConnectionControls();
                }
            }

            lifetime.Cancel();
            await monitor;
            lifetime.Dispose();
            if (wasCurrent && failed && !closing)
            {
                DispatcherQueue.TryEnqueue(() => TriggerFallback(lifetime));
            }
        }
    }

    private void TriggerFallback(CancellationTokenSource? origin, ProfileItem? failed = null)
    {
        if (!profiles.FallbackEnabled || closing || busy || transitioning || activeDialog is not null ||
            (connectionCancellation is not null && !ReferenceEquals(connectionCancellation, origin)))
        {
            return;
        }

        var current = failed ?? profileRows.FirstOrDefault(row => row.IsActive);
        if (current is null || !profileRows.Contains(current))
        {
            return;
        }

        fallbackExcluded.Add(RowIdentity(current));
        var next = NextFallbackCandidate(current);
        if (next is null)
        {
            if (!fallbackExhausted)
            {
                fallbackExhausted = true;
                var exhausted = L("FallbackExhausted");
                logs.Enqueue(exhausted);
                Notify(exhausted, InfoBarSeverity.Warning);
            }

            return;
        }

        var message = string.Format(L("FallbackSwitching"), next.Name);
        logs.Enqueue(message);
        Notify(message);
        _ = TransitionConnectionAsync(next, fromFallback: true);
    }

    private static string RowIdentity(ProfileItem row) =>
        row.AmneziaKey ?? (row.IsVless ? "vless:" : "ssh:") + row.Name;

    private ProfileItem[] SameKindRows(ProfileItem current) => profileRows
        .Where(row => row.CanStart && row.IsVless == current.IsVless &&
            (row.AmneziaKey is not null) == (current.AmneziaKey is not null))
        .ToArray();

    private ProfileItem[] RelatedRows(ProfileItem current) => SameKindRows(current)
        .Where(row => string.Equals(row.GroupId, current.GroupId, StringComparison.Ordinal))
        .ToArray();

    private ProfileItem? NextFallbackCandidate(ProfileItem current)
    {
        var scope = RelatedRows(current);
        var candidates = scope
            .Where(row => !ReferenceEquals(row, current) && !fallbackExcluded.Contains(RowIdentity(row)))
            .ToList();
        if (candidates.Count == 0)
        {
            candidates = SameKindRows(current)
                .Where(row => !scope.Contains(row) && !ReferenceEquals(row, current) &&
                    !fallbackExcluded.Contains(RowIdentity(row)))
                .ToList();
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var index = Array.IndexOf(profileRows, current);
        return candidates.OrderBy(row =>
        {
            var offset = Array.IndexOf(profileRows, row) - index;
            return offset <= 0 ? offset + profileRows.Length : offset;
        }).First();
    }

    private async Task<ProfileItem?> SelectServerAutomaticallyAsync(ProfileItem current)
    {
        var scope = RelatedRows(current);
        if (scope.Length < 2 || pinging || closing)
        {
            return current;
        }

        using var cancellation = new CancellationTokenSource();
        autoSelectCancellation = cancellation;
        autoSelecting = true;
        UpdateConnectionControls();
        Notify(L("AutoMeasuring"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var measured = await MeasureCandidatesAsync(scope, deadline.Token);
            if (cancellation.IsCancellationRequested)
            {
                return null;
            }

            var best = BestMeasured(scope, measured);
            if (best is null)
            {
                var rest = SameKindRows(current).Where(row => !scope.Contains(row)).ToArray();
                if (rest.Length > 0)
                {
                    measured = await MeasureCandidatesAsync(rest, deadline.Token);
                    if (cancellation.IsCancellationRequested)
                    {
                        return null;
                    }

                    best = BestMeasured(rest, measured);
                }
            }

            if (best is null)
            {
                var unavailable = L("AutoNoServers");
                logs.Enqueue(unavailable);
                Notify(unavailable, InfoBarSeverity.Warning);
                return current;
            }

            var message = string.Format(L("AutoSelected"), best.Value.Item.Name, best.Value.Milliseconds);
            logs.Enqueue(message);
            Notify(message);
            return best.Value.Item;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            autoSelectCancellation = null;
            autoSelecting = false;
            if (!closing)
            {
                UpdateConnectionControls();
            }
        }
    }

    private static (ProfileItem Item, int Milliseconds)? BestMeasured(IEnumerable<ProfileItem> candidates, IReadOnlyDictionary<ProfileItem, int> measured) =>
        candidates.Where(measured.ContainsKey)
            .OrderBy(candidate => measured[candidate])
            .Select(candidate => ((ProfileItem Item, int Milliseconds)?)(candidate, measured[candidate]))
            .FirstOrDefault();

    private async Task<Dictionary<ProfileItem, int>> MeasureCandidatesAsync(IReadOnlyList<ProfileItem> candidates, CancellationToken cancellation)
    {
        var results = new ConcurrentDictionary<ProfileItem, int>();
        var bundledExecutable = new Lazy<string?>(() => dependencies.Check().SingBoxPath);
        using var gate = new SemaphoreSlim(MaxConcurrentBackgroundJobs);
        try
        {
            await Task.WhenAll(candidates.Select(MeasureAsync));
        }
        catch (OperationCanceledException)
        {
            // Keep whatever was measured before the deadline or cancellation.
        }

        return new Dictionary<ProfileItem, int>(results);

        async Task MeasureAsync(ProfileItem profile)
        {
            await gate.WaitAsync(cancellation);
            try
            {
                var source = FindPingProfile(profile);
                if (source is null)
                {
                    return;
                }

                var resultsByName = PingResults(profile);
                var key = profile.AmneziaKey ?? profile.Name;
                try
                {
                    var hintMode = vlessMode;
                    var elapsed = await Task.Run(() => source switch
                    {
                        VlessProfile vless => MeasureVlessLatencyAsync(vless, hintMode, bundledExecutable, cancellation),
                        SshProfile ssh => SshLatencyTester.MeasureAsync(ssh.Host, ssh.SshPort, cancellation),
                        string protectedKey => MeasureAmneziaLatencyAsync(protectedKey, cancellation),
                        _ => throw new InvalidOperationException()
                    }, cancellation);
                    var milliseconds = Math.Max(1, (int)Math.Round(elapsed.TotalMilliseconds));
                    results[profile] = milliseconds;
                    resultsByName[key] = milliseconds;
                    logs.Enqueue($"{profile.Name}: {UiText.Format("PingResult", milliseconds)}");
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    resultsByName[key] = null;
                    logs.Enqueue($"{profile.Name}: {exception.Message}");
                }

                var (text, brush) = GetPingResult(profile);
                profileRows.FirstOrDefault(row => row.AmneziaKey == profile.AmneziaKey && row.IsVless == profile.IsVless &&
                    SameName(row.Name, profile.Name))?.UpdateLatency(text, brush);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private (Func<CancellationToken, Task<int>> Run, ConnectionMode Mode, WebProxy? Proxy) PrepareBalancedConnection(VlessProfile anchor)
    {
        var subscriptionId = anchor.Subscription?.Id ?? throw new InvalidOperationException(L("MissingVlessProfile"));
        var candidates = BalanceCandidates(subscriptionId);
        var executable = candidates.Select(profile => ExistingFile(profile.SingBoxPath)).FirstOrDefault(path => path is not null)
            ?? dependencies.Check().SingBoxPath
            ?? throw new InvalidOperationException(L("SingBoxUnavailable"));
        var tunTemplate = ExistingFile(anchor.TunConfigPath)
            ?? candidates.Select(profile => ExistingFile(profile.TunConfigPath)).FirstOrDefault(path => path is not null);
        var proxyTemplate = ExistingFile(anchor.SystemProxyConfigPath)
            ?? candidates.Select(profile => ExistingFile(profile.SystemProxyConfigPath)).FirstOrDefault(path => path is not null);
        var useTun = vlessMode == ConnectionMode.SystemProxy && proxyTemplate is not null
            ? false
            : tunTemplate is not null;
        var front = useTun ? tunTemplate : proxyTemplate;
        if (front is null)
        {
            throw new InvalidOperationException(L(useTun ? "MissingTunConfig" : "MissingProxyConfig"));
        }

        var servers = candidates
            .Select(profile => ExistingFile(profile.TunConfigPath) ?? ExistingFile(profile.SystemProxyConfigPath))
            .OfType<string>()
            .ToArray();
        var proxyPort = useTun ? 0 : SingBoxBalancer.ReadInboundListenPort(File.ReadAllText(front)) ?? anchor.SystemProxyPort;
        var config = new BalancedSingBoxConfig(executable, front, servers, proxyPort,
            useTun && !profiles.TunnelSelectedOnly ? profiles.DirectRules.ToArray() : null, profiles.TlsFragmentation, BuildAdvancedRouting(useTun));
        return (
            token => session.RunSingBoxBalancedAsync(config, token),
            useTun ? ConnectionMode.SingBoxTun : ConnectionMode.SystemProxy,
            useTun ? null : new WebProxy($"http://127.0.0.1:{proxyPort}"));
    }

    private bool? connectionHealthy;

    private async Task MonitorConnectionAsync(WebProxy? proxy, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        var failures = 0;
        using var handler = new HttpClientHandler { UseProxy = proxy is not null, Proxy = proxy, UseCookies = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            while (true)
            {
                var interval = connectionHealthy == true && !profiles.FallbackEnabled ? 15 : 5;
                await Task.Delay(TimeSpan.FromSeconds(interval), token);
                if (amneziaConnection is not null && !amneziaReady) continue;

                bool healthy;
                try
                {
                    await SingBoxLatencyTester.MeasureConnectivityAsync(client, token);
                    healthy = true;
                }
                catch (InvalidOperationException)
                {
                    healthy = false;
                }

                if (token.IsCancellationRequested || closing || connectionCancellation != lifetime) return;
                if (healthy)
                {
                    failures = 0;
                    if (fallbackExcluded.Count > 0)
                    {
                        fallbackExcluded.Clear();
                        fallbackExhausted = false;
                    }
                }
                else
                {
                    failures++;
                }

                if (connectionHealthy != healthy)
                {
                    connectionHealthy = healthy;
                    logs.Enqueue(L(healthy ? "Connected" : "ConnectionLost"));
                    UpdateConnectionControls();
                }

                if (!healthy && failures >= 2)
                {
                    TriggerFallback(lifetime);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private Task<Func<CancellationToken, Task<int>>> PrepareConnectionAsync(
        ConnectionMode mode,
        SshProfile? ssh,
        VlessProfile? vless,
        IReadOnlyList<SingBoxDirectRule> rules,
        SingBoxTlsFragmentOptions? fragmentation,
        SingBoxAdvancedRouting? routing,
        CancellationToken cancellation)
    {
        return Task.Run<Func<CancellationToken, Task<int>>>(async () =>
        {
            cancellation.ThrowIfCancellationRequested();
            if (mode is ConnectionMode.Socks or ConnectionMode.Route)
            {
                var profile = ssh ?? throw new InvalidOperationException(L("MissingSshProfile"));
                var credentials = ProfileStore.UnprotectPassword(profile.EncryptedPassword);
                var sshExecutable = ExistingFile(profile.SshPath) ??
                    (string.IsNullOrWhiteSpace(profile.SshPath) ? TunnelSession.ResolveExecutable("ssh") : null)
                    ?? throw new InvalidOperationException(L("SshUnavailable"));
                var config = new ConnectConfig(profile.User, profile.Host, profile.LocalPort, IPAddress.Loopback,
                    profile.SshPort, profile.IdentityPath, sshExecutable,
                    string.IsNullOrEmpty(credentials) ? null : credentials, []);
                if (mode == ConnectionMode.Socks)
                {
                    return token => session.RunSocksAsync(config, token);
                }

                if (!Administrator)
                {
                    throw new InvalidOperationException(L("ElevationRequired"));
                }

                var tun2Socks = ExistingFile(profile.Tun2SocksPath) ?? dependencies.Check().Tun2SocksPath
                    ?? throw new InvalidOperationException(L("Tun2SocksUnavailable"));
                var primary = PrimaryNetwork.Resolve(profile.PrimaryInterface,
                    profile.PrimaryGateway is { Length: > 0 } gateway ? IPAddress.Parse(gateway) : null);
                if (primary.Status != PrimaryRouteStatus.Resolved)
                {
                    throw new InvalidOperationException(primary.Status switch
                    {
                        PrimaryRouteStatus.InterfaceUnavailable => string.Format(L("PrimaryInterfaceUnavailable"), primary.InterfaceName),
                        PrimaryRouteStatus.GatewayUnavailable => string.Format(L("PrimaryGatewayUnavailable"), primary.InterfaceName),
                        _ => L("PrimaryAdapterMissing")
                    });
                }

                logs.Enqueue(string.Format(L("PrimaryRouteSelected"), primary.InterfaceName, primary.Gateway));
                var route = new RouteConfig(config,
                    tun2Socks,
                    primary.InterfaceName!,
                    profile.TunName,
                    IPAddress.Parse(profile.TunAddress),
                    IPAddress.Parse("255.255.255.0"),
                    IPAddress.Parse(profile.DnsServer),
                    true,
                    primary.Gateway,
                    await ResolveIpv4Async(profile.Host, cancellation));
                return token => session.RunRouteAsync(route, token);
            }

            var singBox = vless ?? throw new InvalidOperationException(L("MissingVlessProfile"));
            var executable = ExistingFile(singBox.SingBoxPath) ?? dependencies.Check().SingBoxPath
                ?? throw new InvalidOperationException(L("SingBoxUnavailable"));
            if (mode == ConnectionMode.SingBoxTun)
            {
                var config = ExistingFile(singBox.TunConfigPath) ?? throw new InvalidOperationException(L("MissingTunConfig"));
                return token => session.RunSingBoxAsync(new SingBoxConfig(executable, config, rules, fragmentation, routing), token);
            }

            var proxyConfig = ExistingFile(singBox.SystemProxyConfigPath) ?? throw new InvalidOperationException(L("MissingProxyConfig"));
            return token => session.RunSingBoxSystemProxyAsync(
                new SingBoxSystemProxyConfig(executable, proxyConfig, singBox.SystemProxyPort, fragmentation, routing), token);
        }, cancellation);
    }

    private void LogConnectionFailure(string message)
    {
        logs.Enqueue(message);
        Notify(message, InfoBarSeverity.Error);
    }

    private async Task MeasureProfilesAsync(IReadOnlyList<ProfileItem> queue)
    {
        if (queue.Count == 0 || pinging || busy || closing)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        pingCancellation = cancellation;
        pinging = true;
        pingQueue = queue;
        UpdatePingResult();
        UpdateConnectionControls();
        var multiple = queue.Count > 1;
        try
        {
            if (multiple)
            {
                var cancel = new Button { Content = L("Cancel") };
                cancel.Click += (_, _) => cancellation.Cancel();
                Notice.ActionButton = cancel;
            }

            pingTask = MeasureQueueAsync(queue, cancellation.Token);
            await pingTask;
            if (multiple)
            {
                logs.Enqueue(L("PingAllComplete"));
                Notify(L("PingAllComplete"));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Notify(L("OperationCanceled"));
        }
        catch (Exception exception)
        {
            ReportError(exception);
        }
        finally
        {
            pingTask = null;
            pingCancellation = null;
            pingQueue = null;
            pinging = false;
            if (multiple)
            {
                Notice.ActionButton = null;
            }

            if (!closing)
            {
                UpdatePingResult();
                UpdateConnectionControls();
            }
        }
    }

    private async Task MeasureQueueAsync(IReadOnlyList<ProfileItem> queue, CancellationToken cancellation)
    {
        var bundledExecutable = new Lazy<string?>(() => dependencies.Check().SingBoxPath);
        using var gate = new SemaphoreSlim(MaxConcurrentBackgroundJobs);
        var measured = 0;
        await Task.WhenAll(queue.Select(MeasureOneAsync));

        async Task MeasureOneAsync(ProfileItem profile)
        {
            await gate.WaitAsync(cancellation);
            try
            {
                if (queue.Count > 1)
                {
                    Notify(string.Format(L("LatencyProgress"), ++measured, queue.Count));
                }

                var source = FindPingProfile(profile);
                if (source is null)
                {
                    return;
                }

                var results = PingResults(profile);
                var key = profile.AmneziaKey ?? profile.Name;
                try
                {
                    var hintMode = vlessMode;
                    var elapsed = await Task.Run(() => source switch
                    {
                        VlessProfile vless => MeasureVlessLatencyAsync(vless, hintMode, bundledExecutable, cancellation),
                        SshProfile ssh => SshLatencyTester.MeasureAsync(ssh.Host, ssh.SshPort, cancellation),
                        string protectedKey => MeasureAmneziaLatencyAsync(protectedKey, cancellation),
                        _ => throw new InvalidOperationException()
                    }, cancellation);
                    var milliseconds = Math.Max(1, (int)Math.Round(elapsed.TotalMilliseconds));
                    if (ReferenceEquals(source, FindPingProfile(profile)))
                    {
                        results[key] = milliseconds;
                    }

                    logs.Enqueue($"{profile.Name}: {UiText.Format("PingResult", milliseconds)}");
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    var message = $"{profile.Name}: {exception.Message}";
                    logs.Enqueue(message);
                    if (ReferenceEquals(source, FindPingProfile(profile)))
                    {
                        results[key] = null;
                        if (queue.Count == 1)
                        {
                            Notify(message, InfoBarSeverity.Error);
                        }
                    }
                }

                if (ReferenceEquals(source, FindPingProfile(profile)))
                {
                    var (text, brush) = GetPingResult(profile);
                    profileRows.FirstOrDefault(row => row.AmneziaKey == profile.AmneziaKey && row.IsVless == profile.IsVless && SameName(row.Name, profile.Name))
                        ?.UpdateLatency(text, brush);
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private static async Task<TimeSpan> MeasureAmneziaLatencyAsync(string key, CancellationToken cancellation)
    {
        var config = AmneziaWgConfig.Parse(ProfileStore.UnprotectPassword(key));
        var endpoint = config.Config.Split('\n').Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
            .First(pair => pair.Length == 2 && pair[0].Equals("Endpoint", StringComparison.OrdinalIgnoreCase))[1];
        var host = new Uri($"udp://{endpoint}").DnsSafeHost;
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(host, TimeSpan.FromSeconds(5), cancellationToken: cancellation);
        if (reply.Status != IPStatus.Success) throw new InvalidOperationException($"ICMP: {reply.Status}");
        return TimeSpan.FromMilliseconds(reply.RoundtripTime);
    }

    private object? FindPingProfile(ProfileItem item) => item.AmneziaKey is { } key
        ? amneziaLabels.ContainsKey(key) ? key : null
        : item.IsVless
        ? profiles.Vless.Find(profile => SameName(profile.Name, item.Name))
        : profiles.Ssh.Find(profile => SameName(profile.Name, item.Name));

    private Task<TimeSpan> MeasureVlessLatencyAsync(
        VlessProfile profile, ConnectionMode preferredMode, Lazy<string?> bundledExecutable, CancellationToken cancellation)
    {
        var mode = AvailableVlessMode(profile, preferredMode);
        var config = ExistingFile(mode == ConnectionMode.SystemProxy ? profile.SystemProxyConfigPath : profile.TunConfigPath)
            ?? throw new InvalidOperationException(L(mode == ConnectionMode.SingBoxTun ? "MissingTunConfig" : "MissingProxyConfig"));
        var executable = ExistingFile(profile.SingBoxPath) ?? bundledExecutable.Value
            ?? throw new InvalidOperationException(L("SingBoxUnavailable"));
        return SingBoxLatencyTester.MeasureAsync(executable, config, cancellation);
    }

    private Task InstallDependenciesAsync()
    {
        return RunOperationAsync(async cancellation =>
        {
            Notify(L("InstallingDependencies"));
            var cancel = new Button { Content = L("Cancel") };
            cancel.Click += (_, _) => operationCancellation?.Cancel();
            Notice.ActionButton = cancel;
            try
            {
                await dependencies.InstallAllAsync(new Progress<string>(logs.Enqueue), cancellation);
                Notify(L("DependenciesReady"), InfoBarSeverity.Success);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Notify(L("OperationCanceled"));
                throw;
            }
            finally
            {
                Notice.ActionButton = null;
            }
        });
    }

    private async Task RemoveDependenciesAsync()
    {
        var content = new TextBlock { Text = L("RemoveDependenciesQuestion"), TextWrapping = TextWrapping.Wrap };
        var dialog = CreateDialog(L("RemoveDependencies"), content, L("RemoveDependencies"));
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        if (connectionTask is not null || pinging)
        {
            Notify(L("DependencyRemovalUnavailable"));
            return;
        }

        await RunOperationAsync(async cancellation =>
        {
            try
            {
                await Task.Run(() => dependencies.RemoveAllAsync(cancellation), cancellation);
                var message = L("DependenciesRemoved");
                logs.Enqueue(message);
                Notify(message, InfoBarSeverity.Success);
            }
            catch (AggregateException exception)
            {
                var message = string.Join(Environment.NewLine, exception.InnerExceptions.Select(error => error.Message));
                logs.Enqueue(message);
                Notify(message, InfoBarSeverity.Error);
            }
        });
    }

    private async Task RepairWintunAsync()
    {
        var content = new TextBlock { Text = L("RepairQuestion"), TextWrapping = TextWrapping.Wrap };
        if (await ShowDialogAsync(CreateDialog(L("RepairWintun"), content, L("RepairWintun"))) != ContentDialogResult.Primary)
        {
            return;
        }

        await RunOperationAsync(async cancellation =>
        {
            var repair = new WintunRepairService();
            var progress = new Progress<string>(message =>
            {
                logs.Enqueue(message);
                Notify(message);
            });
            await repair.RemoveTun2SocksAdaptersAsync(progress, cancellation);
        });
    }

    private static string? ExistingFile(string? path) => File.Exists(path) ? path : null;

    private static async Task<IPAddress> ResolveIpv4Async(string host, CancellationToken cancellation)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellation);
        return addresses.FirstOrDefault() ?? throw new InvalidOperationException(string.Format(L("UnresolvedIpv4"), host));
    }
}
