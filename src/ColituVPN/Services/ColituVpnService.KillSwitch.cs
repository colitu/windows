using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ServiceLib.Handler.Builder;
using ServiceLib.Handler.Fmt;
using ServiceLib.Services.CoreConfig;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Helper;

namespace v2rayN.Services;

public partial class ColituVpnService
{
    // ── Kill switch ────────────────────────────────────────────────────────
    // The Colitu kill-switch service (ColituKillSwitchService.exe, LocalSystem) owns persistent WFP
    // filters: a crash of this app or of the core leaves the internet closed. Builds without the
    // service (or a stopped service) fall back to the old dynamic WFP session in this process,
    // which Windows removes when the process dies, and say so.

    private enum KillSwitchBackend
    {
        None,
        Service,
        Dynamic
    }

    private readonly ColituKillSwitch _dynamicKillSwitch = new();
    private readonly ColituKillSwitchClient _killSwitchService = new();
    private readonly SemaphoreSlim _killSwitchLock = new(1, 1);
    private volatile bool _serviceArmed;
    private bool _killSwitchFallbackWarned;
    private bool _killSwitchProxyWarned;
    /// <summary>Server endpoints of the current connection attempt (address, port, transport).</summary>
    private List<(string Address, int Port, string Protocol)>? _killSwitchServers;
    /// <summary>A transport of the current attempt hops over a UDP port range (Hysteria2 mport).</summary>
    private bool _killSwitchPortHopping;
    /// <summary>Fail-closed rules: what a failed or cancelled connect does with the kill switch (ColituKillSwitchHold).</summary>
    private readonly ColituKillSwitchHold _hold;

    bool IColituKillSwitchControl.Engaged => KillSwitchEngaged;

    Task IColituKillSwitchControl.ReleaseAsync(string reason) => ReleaseKillSwitchAsync(reason);

    /// <summary>The cores' bootstrap resolvers (EnsureCoreReadyAsync): reachable outside the tunnel to find the DoH servers.</summary>
    private static readonly string[] BootstrapResolvers = ["1.1.1.1", "8.8.8.8"];

    /// <summary>Last good addresses of <see cref="PinnedAppHosts"/>, kept across runs (<see cref="ColituPinnedHosts.LoadSaved"/>).</summary>
    internal const string PinnedHostsFile = "colitu-pinned-hosts.json";

    /// <summary>
    /// Pins the app's hosts again (<see cref="PinnedAppHosts"/>). While the kill switch already
    /// blocks the system resolver and every host has addresses (saved or from earlier), the
    /// refresh goes on in the background: waiting for it only cost the resolver timeouts (4 s per
    /// connect after a crash or a reboot with auto-connect).
    /// </summary>
    private protected virtual Task RefreshAppPinsAsync(CancellationToken token)
    {
        var hosts = PinnedAppHosts().Where(host => !string.IsNullOrWhiteSpace(host)).ToList();
        var refresh = ColituPinnedHosts.RefreshAsync(hosts, token);
        if (!ShouldAwaitPinRefresh(KillSwitchEngaged, hosts.All(host => ColituPinnedHosts.AddressesOf(host).Count > 0)))
        {
            _ = refresh.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return Task.CompletedTask;
        }
        return refresh;
    }

    /// <summary>A connect waits for the pin refresh unless the kill switch already blocks the resolver and every host is pinned.</summary>
    internal static bool ShouldAwaitPinRefresh(bool killSwitchEngaged, bool everyHostPinned) => !(killSwitchEngaged && everyHostPinned);

    /// <summary>Hosts the app itself calls while the kill switch is armed: the panel API and the update manifest.</summary>
    private static IEnumerable<string?> PinnedAppHosts()
    {
        // Every API base and list URL of the signed endpoint list: failover must never hit the kill switch.
        foreach (var url in ColituAuthService.Instance.PinnedUrls())
        {
            yield return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
        }
    }

    /// <summary>True while the kill switch is blocking traffic outside the VPN.</summary>
    public virtual bool KillSwitchEngaged => _serviceArmed || _dynamicKillSwitch.IsEngaged;

    /// <summary>The internet stays blocked because Colitu closed while connected (crash, power loss).</summary>
    public bool KillSwitchHeldAfterCrash => _hold.HeldFromPreviousRun;

    /// <summary>The internet stays blocked because a connect failed (fail-closed), by hand or automatically after a crash.</summary>
    public bool KillSwitchHeldAfterFailure => _hold.HeldAfterFailure
        && Status is not (ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting);

    /// <summary>Fail-closed: whether a failed connect releases an armed kill switch (<see cref="ColituKillSwitchHold.ReleaseAfterFailure"/>).</summary>
    internal static bool ReleaseKillSwitchAfterFailure(bool killSwitchEnabled, bool devicePaused, bool planError)
        => ColituKillSwitchHold.ReleaseAfterFailure(killSwitchEnabled, devicePaused, planError);

    /// <summary>
    /// With the kill switch on, it stays armed for the whole session in both modes: from before the
    /// first packet of a connection until the user disconnects. In proxy mode that also means apps
    /// that ignore the system proxy have no internet while protected (the user is told once).
    /// </summary>
    private async Task ApplyKillSwitchForConnectedTunnelAsync()
    {
        if (Preferences.KillSwitchEnabled)
        {
            await EngageKillSwitchAsync(EffectiveTunMode ? "TUN session" : "proxy session");
        }
        else
        {
            // Called for a tunnel that is up (or about to be): a core without strict route is
            // restarted with it before the filters go, or the release waits for the lock.
            await ReleaseKillSwitchWithStrictRouteAsync("kill switch is off", coreUp: true);
        }
    }

    /// <summary>
    /// Arms (or re-arms with the current allow list) the kill switch. Re-arming replaces the
    /// filters in one WFP transaction, so there is no open moment between two allow lists.
    /// </summary>
    private protected async Task<bool> EngageKillSwitchAsync(string reason)
    {
        await _killSwitchLock.WaitAsync();
        try
        {
            if (_userDisconnected || !Preferences.KillSwitchEnabled)
            {
                // The user disconnected or turned it off while this waited: arming now would leave the internet closed.
                LogConnection($"Kill switch not armed ({reason}): no longer wanted");
                return false;
            }
            return await ArmFiltersAsync(reason);
        }
        finally
        {
            _killSwitchLock.Release();
        }
    }

    /// <summary>Under <see cref="_killSwitchLock"/>.</summary>
    private protected virtual async Task<bool> ArmFiltersAsync(string reason)
    {
        var preferences = Preferences;
        var tun = EffectiveTunMode;
        // Known once this connection's settings are imported (the server's country decides the regional rule).
        var directRouting = _killSwitchServers != null && RussianSitesDirect();
        var arm = BuildKillSwitchArm(preferences, tun, _killSwitchServers, directRouting, BootstrapResolvers,
            keepAfterReboot: preferences.AutoConnectEnabled && LaunchAtStartup, portHopping: _killSwitchPortHopping);

        if (_killSwitchService.ServiceInstalled)
        {
            try
            {
                var response = await _killSwitchService.ArmAsync(arm, reason);
                if (response.Ok && response.Status?.Armed == true)
                {
                    _serviceArmed = true;
                    if (_dynamicKillSwitch.IsEngaged)
                    {
                        _dynamicKillSwitch.Release();
                    }
                    LogConnection($"Kill switch armed by the service ({reason}; {response.Status.Filters} filters, cores={arm.CoreAccess}, endpoints={arm.Endpoints?.Count ?? 0}, split={arm.SplitMode})");
                    WarnProxyModeOnce(tun);
                    return true;
                }
                LogConnection($"Kill-switch service refused to arm: {response.Error}");
            }
            catch (Exception ex) when (ex is ColituKillSwitchUnavailableException or ArgumentException)
            {
                LogConnection($"Kill-switch service unavailable: {ex.Message}");
            }
        }

        return EngageDynamicFallback(reason, preferences, tun);
    }

    private bool EngageDynamicFallback(string reason, ColituVpnPreferences preferences, bool tun)
    {
        if (!_killSwitchFallbackWarned)
        {
            _killSwitchFallbackWarned = true;
            Notice?.Invoke("warn.killSwitchFallback");
        }
        if (_dynamicKillSwitch.IsEngaged)
        {
            return true;
        }
        var (splitMode, apps, _) = ColituSplitTunnel.KillSwitchEntries(preferences, tun);
        if (splitMode == Colitu.KillSwitch.KsProtocol.SplitOnly)
        {
            // The fallback can only block everything but a few programs: it can't express "only these apps".
            LogConnection($"Kill switch not engaged ({reason}): the in-app fallback can't do \"only selected apps use the VPN\"");
            return false;
        }
        try
        {
            var programs = new List<string>
            {
                Utils.GetBinPath("xray.exe", "xray"),
                Utils.GetBinPath("sing-box.exe", "sing_box"),
                // gecko-client (ColituGecko) dials out itself: permitted like the cores (the service does the same).
                ColituGecko.DefaultPath,
                Environment.ProcessPath ?? ""
            };
            programs.AddRange(apps);
            _dynamicKillSwitch.Engage(programs, preferences.KillSwitchAllowLan);
            LogConnection($"Kill switch engaged in the app, without the service ({reason}); it ends if the app closes");
            WarnProxyModeOnce(tun);
            return true;
        }
        catch (Exception ex)
        {
            LogConnection($"Kill switch could not be engaged: {ex.Message}");
            Notice?.Invoke("err.killSwitch");
            return false;
        }
    }

    private void WarnProxyModeOnce(bool tun)
    {
        if (!tun && !_killSwitchProxyWarned)
        {
            _killSwitchProxyWarned = true;
            Notice?.Invoke("warn.killSwitchProxy");
        }
    }

    private async Task ReleaseKillSwitchAsync(string reason)
    {
        await _killSwitchLock.WaitAsync();
        try
        {
            _hold.Released();
            await DisarmFiltersAsync(reason);
        }
        finally
        {
            _killSwitchLock.Release();
        }
    }

    /// <summary>Under <see cref="_killSwitchLock"/>.</summary>
    private protected virtual async Task DisarmFiltersAsync(string reason)
    {
        if (_serviceArmed)
        {
            try
            {
                var response = await _killSwitchService.DisarmAsync(reason);
                _serviceArmed = !response.Ok;
                LogConnection(response.Ok ? $"Kill switch released by the service ({reason})" : $"Kill-switch service could not disarm: {response.Error}");
            }
            catch (ColituKillSwitchUnavailableException ex)
            {
                // The service is gone; its filters are persistent, so remove them here (the app is elevated).
                LogConnection($"Kill-switch service unavailable while releasing ({ex.Message}); removing its filters directly");
                try
                {
                    new Colitu.KillSwitch.WfpFirewall().RemoveFilters();
                    _serviceArmed = false;
                }
                catch (Exception removeError)
                {
                    LogConnection($"Removing the kill-switch filters failed: {removeError.Message}");
                }
            }
        }
        if (_dynamicKillSwitch.IsEngaged)
        {
            _dynamicKillSwitch.Release();
            LogConnection($"Kill switch released ({reason})");
        }
    }

    /// <summary>The kill switch held the internet closed since the last run; the planned auto-connect will not happen.</summary>
    public async Task ReleaseHeldKillSwitchAsync(string reason)
    {
        if (!await _hold.ReleaseHeldAsync(reason, Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting))
        {
            return;
        }
        Notice?.Invoke("info.killSwitchRecovered");
        StatusChanged?.Invoke(Status);
    }

    /// <summary>
    /// The allow list for the kill-switch service. Before the server is known (or while its address
    /// is a host name) the cores get only the bootstrap resolvers or, for a host name, full access;
    /// direct routing (the regional rule, split tunnelling) needs the cores to reach anything.
    /// </summary>
    internal static Colitu.KillSwitch.KsArm BuildKillSwitchArm(ColituVpnPreferences preferences, bool tun,
        IEnumerable<(string Address, int Port, string Protocol)>? servers, bool directRouting, IEnumerable<string> resolvers, bool keepAfterReboot,
        bool portHopping = false)
    {
        preferences = preferences.Normalize();
        var endpoints = new List<Colitu.KillSwitch.KsEndpoint>();
        // Port hopping sends to any port of a range (20000-40000) and the service pins single
        // ports: the cores may reach anything (as for a host name); other apps stay blocked.
        var coreFull = directRouting || portHopping;
        foreach (var (address, port, protocol) in servers ?? [])
        {
            if (!Colitu.KillSwitch.KsValidator.TryParseHostAddress(address, out var ip) || port is < 1 or > 65535)
            {
                // The core resolves a host name itself: no address to pin the cores to.
                coreFull = true;
                continue;
            }
            endpoints.Add(new Colitu.KillSwitch.KsEndpoint
            {
                Ip = ip.ToString(),
                Port = port,
                Proto = protocol switch
                {
                    "hysteria2" => "udp",
                    // XHTTP can run over HTTP/3 (QUIC).
                    "vless-xhttp" => "any",
                    _ => "tcp"
                }
            });
        }
        foreach (var resolver in resolvers)
        {
            endpoints.Add(new Colitu.KillSwitch.KsEndpoint { Ip = resolver, Port = 53, Proto = "any" });
        }

        var (splitMode, apps, networks) = ColituSplitTunnel.KillSwitchEntries(preferences, tun);
        if (splitMode != Colitu.KillSwitch.KsProtocol.SplitOff)
        {
            // Split traffic is sent direct by the core itself.
            coreFull = true;
        }
        return new Colitu.KillSwitch.KsArm
        {
            AllowLan = preferences.KillSwitchAllowLan,
            CoreAccess = coreFull ? Colitu.KillSwitch.KsProtocol.CoreAccessFull : Colitu.KillSwitch.KsProtocol.CoreAccessEndpoints,
            Endpoints = coreFull ? [] : endpoints.DistinctBy(item => (item.Ip, item.Port, item.Proto)).Take(Colitu.KillSwitch.KsProtocol.MaxEndpoints).ToList(),
            SplitMode = splitMode,
            Apps = apps,
            Networks = networks,
            KeepAfterReboot = keepAfterReboot
        };
    }

    /// <summary>
    /// Start-up: the service still blocks from a run that ended without disarming. With auto-connect
    /// the next connection takes the filters over (re-arms them); otherwise they are removed and the
    /// user is told why the internet was blocked.
    /// </summary>
    private async Task RecoverKillSwitchAsync()
    {
        if (!_killSwitchService.ServiceInstalled)
        {
            return;
        }
        Colitu.KillSwitch.KsStatus? status;
        try
        {
            status = (await _killSwitchService.StatusAsync()).Status;
        }
        catch (ColituKillSwitchUnavailableException ex)
        {
            LogConnection($"Kill-switch service unavailable at start-up: {ex.Message}");
            return;
        }
        if (status is not { Armed: true })
        {
            return;
        }
        _serviceArmed = true;
        LogConnection($"The kill switch was still armed from the previous run (since {status.ArmedAt:u}, {status.Reason}, owner alive={status.OwnerAlive}, before boot={status.ArmedBeforeBoot})");
        var preferences = Preferences;
        // Runs before the session is loaded (StartAsync): ask the saved file. With HasSession this was
        // always false here, so the switch opened after every crash and stayed open until the
        // automatic connect armed it again.
        if (preferences.KillSwitchEnabled && preferences.AutoConnectEnabled && ColituAuthService.Instance.HasSavedSession)
        {
            _hold.HoldFromPreviousRun();
            Notice?.Invoke("info.killSwitchHeld");
            return;
        }
        await ReleaseKillSwitchAsync("previous run ended while armed; no auto-connect");
        Notice?.Invoke("info.killSwitchRecovered");
    }

    /// <summary>The core process ended by itself (crash, killed): close the gap now, then recover.</summary>
    private protected void OnCoreExited()
    {
        if (Status != ColituVpnStatus.Connected || _userDisconnected)
        {
            return;
        }
        LogConnection("The VPN core process exited unexpectedly");
        _ = Task.Run(async () =>
        {
            try
            {
                if (Preferences.KillSwitchEnabled)
                {
                    await EngageKillSwitchAsync("VPN core exited");
                }
                if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
                {
                    // A check is running; the next tick sees the stopped core (main or pre-socks).
                    return;
                }
                try
                {
                    if (CanHeal())
                    {
                        await RecoverTunnelAsync("VPN core stopped unexpectedly", coreStopped: true);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _watchdogBusy, 0);
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.OnCoreExited", ex);
            }
        });
    }

    /// <summary>The uninstaller (--colitu-cleanup): the service removes every Colitu WFP object, or this process does.</summary>
    public static void RemoveKillSwitchForUninstall()
    {
        var client = new ColituKillSwitchClient();
        try
        {
            var disarm = client.ServiceInstalled ? client.DisarmAsync("Colitu VPN uninstalled", purge: true) : null;
            if (disarm != null && disarm.Wait(TimeSpan.FromSeconds(10)) && disarm.Result.Ok)
            {
                Logging.SaveLog("Uninstall cleanup: kill-switch service removed its filters");
                return;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"Uninstall cleanup: kill-switch service unavailable ({ex.GetBaseException().Message})");
        }
        try
        {
            new Colitu.KillSwitch.WfpFirewall().RemoveAll();
            Logging.SaveLog("Uninstall cleanup: kill-switch filters removed directly");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("Uninstall cleanup: removing kill-switch filters failed", ex);
        }
    }

    /// <summary>
    /// Turning the kill switch off while connected in TUN mode: the core was started without strict
    /// route (the WFP filters did that job), so it must be restarted with it before the filters go.
    /// </summary>
    internal static bool NeedsStrictRouteBeforeRelease(bool connected, bool tun, bool strictRoute, bool killSwitchEngaged) =>
        connected && tun && !strictRoute && killSwitchEngaged;

    /// <summary>
    /// What to do with the kill switch's WFP filters after the strict-route restart was tried.
    /// A skipped restart (another connect holds the lock, the tunnel is not up) leaves the old
    /// non-strict core running, so the filters stay until a strict core runs.
    /// </summary>
    internal static ColituStrictReleaseAction DecideStrictRelease(bool restartNeeded, ColituCoreRestartOutcome outcome, bool userDisconnected) =>
        !restartNeeded ? ColituStrictReleaseAction.Release
        : outcome switch
        {
            ColituCoreRestartOutcome.Restarted => ColituStrictReleaseAction.Release,
            ColituCoreRestartOutcome.Failed when !userDisconnected => ColituStrictReleaseAction.ReleaseAndReconnect,
            ColituCoreRestartOutcome.Failed => ColituStrictReleaseAction.Release,
            _ => ColituStrictReleaseAction.Defer
        };

    /// <summary>
    /// Releases the kill switch because the user turned it off. A TUN core built without strict
    /// route is restarted with it first while the filters still hold, so Windows never asks the
    /// network adapter's DNS server in between. If that restart cannot run now, the filters stay
    /// (the tunnel keeps working) and the release is retried once the connection lock is free.
    /// </summary>
    private async Task ReleaseKillSwitchWithStrictRouteAsync(string reason, bool? coreUp = null)
    {
        if (await TryReleaseKillSwitchWithStrictRouteAsync(reason, coreUp ?? Status == ColituVpnStatus.Connected) == ColituStrictReleaseAction.Defer)
        {
            LogConnection($"Kill switch release waits for a strict-route core restart ({reason})");
            _ = RetryStrictReleaseAsync(reason);
        }
    }

    private async Task<ColituStrictReleaseAction> TryReleaseKillSwitchWithStrictRouteAsync(string reason, bool coreUp)
    {
        var tun = _config.TunModeItem.EnableTun;
        var restartNeeded = NeedsStrictRouteBeforeRelease(coreUp, tun, _coreStrictRoute, KillSwitchEngaged);
        var outcome = ColituCoreRestartOutcome.Skipped;
        if (restartNeeded)
        {
            _config.TunModeItem.StrictRoute = true;
            await ConfigHandler.SaveConfig(_config);
            outcome = await TryRestartCoreOutcomeAsync($"{reason}, strict route on", quick: true);
        }
        var action = DecideStrictRelease(restartNeeded, outcome, _userDisconnected);
        switch (action)
        {
            case ColituStrictReleaseAction.Release:
                await ReleaseKillSwitchAsync(reason);
                break;
            case ColituStrictReleaseAction.ReleaseAndReconnect:
                // The restart did not bring traffic back: open the internet and reconnect as usual.
                await ReleaseKillSwitchAsync(reason);
                await OnTunnelLostAsync(fresh: true);
                break;
        }
        return action;
    }

    private async Task RetryStrictReleaseAsync(string reason)
    {
        if (Interlocked.Exchange(ref _strictReleaseRetryRunning, 1) == 1)
        {
            return;
        }
        try
        {
            // About five minutes; after that the filters stay until the next connect, which builds
            // the core with strict route and then releases them (ApplyKillSwitchForConnectedTunnelAsync).
            for (var attempt = 0; attempt < 150; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (Preferences.KillSwitchEnabled || !KillSwitchEngaged)
                {
                    return;
                }
                await _connectionLock.WaitAsync();
                _connectionLock.Release();
                if (Status is ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting || Preferences.KillSwitchEnabled)
                {
                    continue;
                }
                if (await TryReleaseKillSwitchWithStrictRouteAsync(reason, Status == ColituVpnStatus.Connected) != ColituStrictReleaseAction.Defer)
                {
                    return;
                }
            }
            LogConnection($"Kill switch release still waits for a strict-route restart ({reason}); it happens on the next connect");
        }
        catch (Exception ex)
        {
            LogConnection($"Kill switch release retry failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _strictReleaseRetryRunning, 0);
        }
    }
}
