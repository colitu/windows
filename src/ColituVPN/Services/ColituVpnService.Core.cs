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
    /// <summary>
    /// <see cref="CoreConfigHandler.ClientConfigPostProcessor"/>: the warm spare, then the tunnel
    /// check inbound, to the main core's config.
    /// </summary>
    private string PostProcessConfig(CoreConfigContext context, string json)
    {
        json = AddCheckInbound(context, ApplyGecko(context, ApplyCsl(context, ApplyWarmSpare(context, ApplyPingRoute(context, json)))));
        // Last, over everything the stages added: Xray 26.10 refuses repeated rule tags.
        return context.RunCoreType == ECoreType.Xray ? ColituXrayRuleTags.Unique(json) : json;
    }

    /// <summary>The tunnel check inbound for the config of the profile being checked (<see cref="_checkIndexId"/>).</summary>
    private string AddCheckInbound(CoreConfigContext context, string json)
    {
        if (_checkIndexId == null || !string.Equals(context.Node?.IndexId, _checkIndexId, StringComparison.Ordinal))
        {
            return json;
        }
        try
        {
            var check = ColituWarmSpare.NewVerifyInbound();
            if (ColituWarmSpare.AddCheckInbound(json, context.RunCoreType == ECoreType.sing_box, check) is { } added)
            {
                _checkInbound = check;
                return added;
            }
            LogConnection("Tunnel check inbound could not be added; checks use the local proxy port");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.AddCheckInbound", ex);
        }
        return json;
    }

    /// <summary>
    /// Probe addresses for the TUN ping rule, from <paramref name="servers"/> (the resolver's cache
    /// usually answers). An empty answer (no server list yet, as at an automatic connect right after
    /// start) keeps the previous addresses; the next core start uses the new ones.
    /// </summary>
    private static string PingTargetsPath() => Utils.GetConfigPath("colitu-ping-targets.json");

    private async Task RefreshPingRouteTargetsAsync(IEnumerable<ColituVpnServer> servers, TimeSpan budget, CancellationToken token = default)
    {
        try
        {
            var targets = await ColituLatency.ResolveTargetsAsync(servers, budget, token);
            if (targets.Count > 0 && !targets.SequenceEqual(_pingRouteTargets))
            {
                _pingRouteTargets = targets;
                ColituPingRoute.SaveTargets(PingTargetsPath(), targets);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Over budget: the previous addresses stay.
        }
    }

    /// <summary>
    /// Every sing-box config that runs the TUN adapter (sing-box alone or the TUN front of an Xray
    /// tunnel) sends the app's own probe connections direct (<see cref="ColituPingRoute"/>).
    /// </summary>
    private string ApplyPingRoute(CoreConfigContext context, string json)
    {
        if (context.RunCoreType != ECoreType.sing_box || !context.IsTunEnabled)
        {
            return json;
        }
        try
        {
            var appPath = _pingRouteAppPath.Value;
            var targets = _pingRouteTargets;
            if (appPath == null || targets.Count == 0)
            {
                LogConnection($"Ping route not added ({(appPath == null ? "the app is not in an admin-only folder" : "no resolved probe address")}); pings rely on the adapter pin");
                return json;
            }
            if (ColituPingRoute.ApplySingbox(json, appPath, targets) is { } routed)
            {
                if (!ReferenceEquals(routed, json))
                {
                    LogConnection($"Ping route: this app's TCP to {targets.Count} probe address(es) on the probe ports goes direct in the TUN config (profile {context.Node?.IndexId})");
                }
                return routed;
            }
            LogConnection("Ping route could not be added to the TUN config; pings rely on the adapter pin");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyPingRoute", ex);
        }
        return json;
    }

    /// <summary>Where a check of the whole tunnel goes: the check inbound, else the local proxy port (routing rules apply there).</summary>
    private (int Port, NetworkCredential? Credentials) TunnelCheckTarget() => _checkInbound is { } check
        ? (check.Port, new NetworkCredential(check.User, check.Password))
        : (AppManager.Instance.GetLocalPort(EInboundProtocol.socks), LocalInboundCredentials());

    /// <summary>The local SOCKS port that carries a request through the tunnel (connection panel, leak test).</summary>
    public (int Port, NetworkCredential? Credentials) TunnelProxy() => TunnelCheckTarget();

    /// <summary>TUN mode is in effect (preference, or the hardened elevated run).</summary>
    public bool TunActive => EffectiveTunMode;

    /// <summary>The local port's per-run account while it asks for one (TUN mode), else null.</summary>
    private NetworkCredential? LocalInboundCredentials() => AppManager.Instance.LocalInboundAuthFor(_config.TunModeItem.EnableTun)
        ? new NetworkCredential(AppManager.Instance.LocalInboundUser, AppManager.Instance.LocalInboundPass)
        : null;

    private protected virtual async Task EnsureCoreReadyAsync()
    {
        if (_coreReady) return;
        await ConfigHandler.InitBuiltinDNS(_config);
        await ConfigHandler.InitBuiltinFullConfigTemplate(_config);
        await ProfileExManager.Instance.Init();
        await CoreManager.Instance.Init(_config, UpdateCoreMessageAsync);
        // v2rayN's built-in resolvers are Chinese; use global ones for the bootstrap of the encrypted DNS.
        _config.SimpleDNSItem ??= new SimpleDNSItem();
        _config.SimpleDNSItem.DirectDNS = "1.1.1.1,8.8.8.8";
        _config.SimpleDNSItem.BootstrapDNS = "1.1.1.1,8.8.8.8";
        // No hosts overrides: they only add DNS rules that sing-box 1.14 rejects without extra evaluate steps.
        _config.SimpleDNSItem.AddCommonHosts = false;
        _config.SimpleDNSItem.UseSystemHosts = false;
        _config.SimpleDNSItem.Hosts = "";
        // Info level makes the cores print every DNS lookup and connection (the user's browsing);
        // warnings and errors still show why the tunnel failed. No access log either.
        _config.CoreBasicItem.Loglevel = "warning";
        _config.CoreBasicItem.LogEnabled = false;
        // Certificates are always checked (Xray 26.6.22+ also refuses "allowInsecure"): an old or
        // edited settings file must not turn that off for every profile.
        _config.CoreBasicItem.DefAllowInsecure = false;
        // The local proxy has no password: it stays on 127.0.0.1, whatever an old or edited
        // settings file says (v2rayN's "allow LAN" would open it to everyone on the network).
        foreach (var inbound in _config.Inbound ?? [])
        {
            inbound.AllowLANConn = false;
        }
        // Hysteria2 is not an Xray protocol; it runs on the bundled sing-box core.
        _config.CoreTypeItem = CoreTypes(ColituSplitTunnel.NeedsSingBox(Preferences, EffectiveTunMode));
        // No declared bandwidth: Hysteria2 then uses BBR, as on Android. v2rayN's 100/100 Mbps
        // default selects Brutal, which sends at 100 Mbps whatever the line can carry; on slower
        // links that means heavy loss and stalls.
        _config.HysteriaItem ??= new HysteriaItem();
        _config.HysteriaItem.UpMbps = 0;
        _config.HysteriaItem.DownMbps = 0;
        // Port hopping (mport on the panel's hysteria2:// links): a new UDP port every 30 s, so a
        // mobile network that throttles one long-lived UDP flow never sees one. Both cores ignore
        // values under 5 s; a stale value from an old settings file must not slow or break the hops.
        _config.HysteriaItem.HopInterval = Global.Hysteria2DefaultHopInt;
        _coreReady = true;
    }

    private protected virtual void EnsureAdministratorForVpn()
    {
        if (Utils.IsWindows() && !Utils.IsAdministrator())
        {
            throw new ColituConnectException(Loc.I["err.admin"]);
        }
    }

    private async Task RestoreProxyPreferenceAsync()
    {
        if (_restoreSysProxyType == null) return;
        _config.SystemProxyItem.SysProxyType = _restoreSysProxyType.Value;
        _restoreSysProxyType = null;
        await ConfigHandler.SaveConfig(_config);
    }

    private async Task RestoreRoutingPreferenceAsync()
    {
        var previousRoutingId = _session.Preferences.PreviousRoutingId;
        if (previousRoutingId.IsNullOrEmpty()) return;

        var previous = await AppManager.Instance.GetRoutingItem(previousRoutingId);
        if (previous != null)
        {
            await ConfigHandler.SetDefaultRouting(_config, previous);
        }

        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = null } };
        }
        SaveState();
    }

    private protected virtual async Task ReloadCoreAsync(CancellationToken token = default)
    {
        var profileItem = await ConfigHandler.GetDefaultServer(_config);
        if (profileItem == null)
        {
            throw new InvalidOperationException("No v2rayN profile is selected.");
        }

        // Send through the physical adapter, never through another VPN's tunnel.
        _config.CoreBasicItem.BindInterface = ColituNetwork.PhysicalInterfaceName();
        // TUN mode: the local SOCKS/HTTP port asks for a per-run account, so other programs and users
        // on this PC cannot use the tunnel through it. System-proxy mode keeps it open (Windows'
        // proxy setting cannot carry credentials); it stays on 127.0.0.1 either way.
        AppManager.Instance.LocalInboundAuth = _config.TunModeItem.EnableTun;
        LogConnection($"Building core config for profile={profileItem.IndexId}, type={profileItem.ConfigType}, outbound interface={_config.CoreBasicItem.BindInterface ?? "auto"}");
        var allResult = await CoreConfigContextBuilder.BuildAll(_config, profileItem);
        _coreStrictRoute = _config.TunModeItem.EnableTun && _config.TunModeItem.StrictRoute;
        if (!allResult.Success)
        {
            var errors = allResult.CombinedValidatorResult.Errors;
            throw new InvalidOperationException(errors.Count > 0 ? string.Join(Environment.NewLine, errors) : "Core config validation failed.");
        }

        var mainContext = allResult.MainResult.Context;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(mainContext.RunCoreType);
        var coreExe = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var coreMsg);
        var configPath = Utils.GetBinConfigPath(Global.CoreConfigFileName);
        LogConnection($"Core config path={configPath}");
        LogConnection(coreExe.IsNotEmpty()
            ? $"Core exe path={coreExe}"
            : $"Core exe missing: {coreMsg}");

        if (coreExe.IsNullOrEmpty())
        {
            throw new InvalidOperationException(coreMsg.IsNotEmpty() ? coreMsg : "Xray/sing-box core executable was not found.");
        }

        await EnsureLocalPortsFreeAsync();
        // Set again by the warm spare when this config gets one.
        _verifyInbound = null;
        _spareVerifyInbound = null;
        _checkInbound = null;
        _checkIndexId = profileItem.IndexId;
        // A csl-client of the previous core cannot reach the new one's inbounds.
        ColituCsl.Instance.Stop();
        _cslRun = null;
        _cslApplied = null;
        // gecko-client of the previous core: its SOCKS account is not in the new config.
        ColituGecko.Instance.Stop();
        _geckoRun = null;
        _geckoApplied = false;
        _geckoDirectRule = false;
        _geckoFailure = null;
        _geckoPlan = PlanGecko(profileItem);
        _cslPlan = PlanCsl(profileItem);
        await CoreManager.Instance.LoadCore(mainContext, allResult.PreSocksResult?.Context);

        // The core needs a moment to load its geo data, longer on the first run
        // while antivirus scans the binary: wait for the local port, not a fixed delay.
        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        var started = Stopwatch.StartNew();
        var listening = false;
        while (started.Elapsed < TimeSpan.FromSeconds(12))
        {
            // The listener table answers at once, so a short poll costs nothing.
            await Task.Delay(100, token);
            if (!CoreManager.Instance.IsCoreRunning)
            {
                throw new InvalidOperationException(_lastCoreMessage.IsNotEmpty()
                    ? $"VPN core failed to start: {_lastCoreMessage}"
                    : $"VPN core failed to start. Check core executable and config path: {coreExe}, {configPath}");
            }
            if (await IsLocalPortListeningAsync(socksPort))
            {
                listening = true;
                break;
            }
        }
        LogConnection($"Core ready check: listening={listening} after {started.ElapsedMilliseconds} ms");
        if (!listening)
        {
            throw new InvalidOperationException($"VPN core started but local SOCKS port {socksPort} is not listening.");
        }
        if (!StartCsl())
        {
            // The core sends TCP to a csl-client that is not there: the same core without CSL.
            await ReloadCoreAsync(token);
            return;
        }
        // The Gecko-only profile: gecko-client carries everything, so it must be up (session) before the check.
        await StartGeckoAsync(_config.TunModeItem.EnableTun, token);

        if (_config.TunModeItem.EnableTun)
        {
            // TUN captures all traffic at the adapter level; the system proxy
            // must stay off or apps would double-route through the local proxy.
            await SetSystemProxyAsync(true);
            LogConnection($"TUN mode active, system proxy disabled. socks={Global.Loopback}:{socksPort}");
            return;
        }

        var proxyResult = await SetSystemProxyAsync(false);
        LogConnection($"System proxy result={proxyResult}, mode={_config.SystemProxyItem.SysProxyType}, socks={Global.Loopback}:{socksPort}, tun={_config.TunModeItem.EnableTun}");
        if (!proxyResult)
        {
            throw new InvalidOperationException("System proxy could not be applied.");
        }
    }

    /// <summary>
    /// A previous core process (crashed app, stuck switch) can keep the local
    /// inbound port bound, which makes the next start fail with
    /// "address already in use". Stop our core, kill orphans, and wait for the
    /// port to be released before starting a new core.
    /// </summary>
    private async Task EnsureLocalPortsFreeAsync()
    {
        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        if (!await IsLocalPortListeningAsync(socksPort))
        {
            return;
        }

        LogConnection($"Local port {socksPort} is already in use; stopping previous VPN core.");
        await StopCoreAsync();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(400);
            if (!await IsLocalPortListeningAsync(socksPort))
            {
                return;
            }
            if (attempt == 3)
            {
                KillOrphanCoreProcesses();
            }
        }

        throw new InvalidOperationException(
            $"Local port {socksPort} is still in use. Close other VPN/proxy apps (or another Colitu instance) and try again.");
    }

    private void KillOrphanCoreProcesses()
    {
        var binPath = Utils.GetBinPath("");
        foreach (var name in new[] { "xray", "sing-box", "v2ray", "mihomo" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = process.MainModule?.FileName ?? "";
                    if (path.IsNotEmpty() && path.StartsWith(binPath, StringComparison.OrdinalIgnoreCase))
                    {
                        LogConnection($"Killing orphan core process {name} (pid {process.Id})");
                        process.Kill(true);
                        process.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Best effort; the port re-check reports if the conflict persists.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }
}
