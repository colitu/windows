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
    /// Reconnects to <paramref name="server"/> (the node the tunnel ran through) without a notice;
    /// the stall mark puts the demoted transport last. When that fails, the usual automatic
    /// reconnect takes over (with its notices: the tunnel is down then).
    /// </summary>
    private async Task SwitchTransportAsync(ColituVpnServer? server, string? detail = null)
    {
        if (Interlocked.Exchange(ref _autoReconnectBusy, 1) == 1)
        {
            return;
        }
        // "Best server" ranks again: the server that just worked on this network comes first
        // (unless it is penalized), and a failure moves on to the next one.
        var target = IsAutoSelection ? null
            : server is { IsMultihop: false, Id.Length: > 0 } ? server
            : SelectedServer ?? FindServer(_session.SelectedServerId);
        var failed = false;
        var transportBefore = _activeTransport;
        StartRecovery(detail ?? "no traffic");
        _autoReconnecting = true;
        try
        {
            if (Preferences.KillSwitchEnabled && !KillSwitchEngaged)
            {
                // Before the core goes down: nothing may leave outside the tunnel meanwhile.
                await EngageKillSwitchAsync("switching transport");
            }
            await _connectionLock.WaitAsync();
            try
            {
                if (_userDisconnected)
                {
                    return;
                }
                SetStatus(ColituVpnStatus.Reconnecting);
                await StopCoreAsync();
                await ConnectCoreAsync(target, quick: true);
                failed = Status != ColituVpnStatus.Connected;
            }
            finally
            {
                _connectionLock.Release();
            }
        }
        catch (Exception ex)
        {
            failed = true;
            LogConnection($"Transport switch did not connect: {ex.Message}");
        }
        finally
        {
            _autoReconnecting = false;
            Interlocked.Exchange(ref _autoReconnectBusy, 0);
        }
        if (!_userDisconnected)
        {
            NoteProtocolSwitch(transportBefore, _activeTransport, !failed);
            if (!failed)
            {
                CompleteRecovery(true);
            }
        }
        if (failed && !_userDisconnected)
        {
            await OnTunnelLostAsync(fresh: true);
        }
    }

    /// <summary>
    /// The tunnel stopped carrying traffic. First look outside the tunnel which part broke:
    /// with no internet at all nothing can be fixed (keep the tunnel, tell the user, wait); when
    /// only the server is unreachable a restart can't help (reconnect, the panel may move to
    /// another node); otherwise restart the core on the same server and transport (a second or
    /// two), and only when that does not help, reconnect from scratch (next transport).
    /// </summary>
    /// <param name="deferAs">The watcher verdict this recovery answers; when nothing could be done now, it is kept for the next miss.</param>
    /// <param name="spareOnOtherServer">The warm spare that died with the primary ran on another server.</param>
    /// <param name="dropReason">The reason the drop and recovery events carry instead of the one read from <paramref name="reason"/> (a recovery after the computer woke up).</param>
    private protected async Task RecoverTunnelAsync(string reason, bool coreStopped = false, ColituWatchAction? deferAs = null, bool spareOnOtherServer = false, string? dropReason = null)
    {
        if (!ColituNetwork.HasPhysicalNetwork())
        {
            if (deferAs is { } noNetwork)
            {
                _watch.Defer(noNetwork);
            }
            if (!_waitingForNetwork)
            {
                _waitingForNetwork = true;
                LogConnection($"{reason}; no network adapter is connected, waiting for the network");
            }
            return;
        }
        _waitingForNetwork = false;
        LogConnection(reason);
        StartRecovery(coreStopped ? null : reason, coreStopped ? "core_crash" : dropReason);
        _pendingDropReason = coreStopped ? "core_crash" : dropReason ?? ColituAcSpec.ReasonOfText(reason);
        if (coreStopped)
        {
            NoteDrop("core_crash");
        }
        if (!coreStopped)
        {
            var path = await DiagnosePathAsync();
            if (!CanHeal())
            {
                if (deferAs is { } cannotHeal)
                {
                    _watch.Defer(cannotHeal);
                }
                return;
            }
            // Three "offline" verdicts in a row (about a minute) while an adapter is connected: the
            // check itself may be what is blocked, so the restart goes ahead anyway.
            if (path == ColituPathState.Offline && ++_offlineVerdicts < 3)
            {
                if (deferAs is { } offline)
                {
                    _watch.Defer(offline);
                }
                LogConnection("No internet outside the tunnel either; keeping the tunnel and waiting for the connection to return");
                if (!_offlineNoticeShown)
                {
                    _offlineNoticeShown = true;
                    Notice?.Invoke("warn.noInternet");
                }
                return;
            }
            _offlineVerdicts = 0;
            if (path == ColituPathState.ServerUnreachable)
            {
                // Not the transport's fault: no stall mark, and fresh settings from the panel
                // (which can move to a healthy node) instead of the cached ones for this server.
                LogConnection("The server does not answer outside the tunnel either; reconnecting");
                NoteFlap("the server stopped answering");
                _pendingDropReason = dropReason ?? "timeout";
                await OnTunnelLostAsync(fresh: true);
                return;
            }
        }
        if (Preferences.KillSwitchEnabled && !KillSwitchEngaged)
        {
            // Before the core goes down for the restart: nothing may leave outside the tunnel meanwhile.
            await EngageKillSwitchAsync("restarting the VPN core");
        }
        // After a watcher verdict one short check is enough (the paths were just seen dead); the
        // full two-round check cost about 11 s before the reconnect could start.
        if (await TryRestartCoreAsync(reason, quick: !coreStopped) || _userDisconnected)
        {
            if (_userDisconnected)
            {
                ColituInsights.Instance.AbandonRecovery();
            }
            else if (Status == ColituVpnStatus.Connected)
            {
                CompleteRecovery(true);
                if (!coreStopped && NoteFlap("a core restart brought it back"))
                {
                    // A restart keeps the same transport: it would freeze again, restart, freeze, for
                    // as long as the session lasts. Now demoted, the reconnect starts on another one.
                    LogConnection($"{_activeTransport} keeps freezing on this network; switching transport");
                    _ = SwitchTransportAsync(ConnectedServer, "transport keeps freezing");
                }
            }
            return;
        }
        if (_activeTransport != null)
        {
            // Only with the internet there outside the tunnel: an outage is nobody's fault.
            var bothPathsDead = deferAs == ColituWatchAction.Reconnect;
            if (await InternetReachableDirectAsync())
            {
                // Primary and spare (another transport) died together: the server or the path to it,
                // not this transport. Marking it put the worst transport first once the outage ended.
                var shortMark = MarkTransportAfterRestart(internetDirect: true, bothPathsDead)
                    && _adaptive.MarkMidSessionStall(_networkKey, ConnectedServer?.Id, _activeTransport, DateTimeOffset.UtcNow, provisional: true);
                if (bothPathsDead && spareOnOtherServer)
                {
                    LogConnection($"Both paths died, the spare on another server too: the network, not server {ConnectedServer?.Id}; server kept");
                }
                if (ShouldLeaveServerAfterRestart(IsAutoSelection, internetDirect: true, bothPathsDead, spareOnOtherServer) && ConnectedServer?.Id is { } deadServer)
                {
                    // Primary and spare carried nothing and a restart did not help: the reconnect
                    // tried this server's transports first (about 9 s) before the next server.
                    _adaptive.Penalize(_networkKey, deadServer, DateTimeOffset.UtcNow);
                    LogConnection($"Server {deadServer} carried nothing after a restart; penalized for 30 minutes, the reconnect starts on the next server");
                }
                SaveState();
                LogConnection(!MarkTransportAfterRestart(internetDirect: true, bothPathsDead)
                    ? $"Transport {_activeTransport} and the warm spare carried nothing together; the transport is not marked"
                    : shortMark
                    ? $"Transport {_activeTransport} stalled; proven here: short penalty, it goes last on this server and network for 90 s"
                    : $"Transport {_activeTransport} stalled; it goes last on this server and network for 10 minutes (6 h once another transport carries traffic here)");
            }
            else
            {
                LogConnection($"Transport {_activeTransport} carried nothing, but there is no internet outside the tunnel either; not marked");
            }
        }
        LogConnection("Restarting the core did not bring traffic back; reconnecting");
        await OnTunnelLostAsync();
    }

    /// <summary>
    /// Automatic mode leaves a server whose primary and spare both died mid-session and a core
    /// restart did not bring back, while the internet works outside the tunnel. Only the primary
    /// dead (no spare): its server's other transports come first, as before. A picked server is
    /// kept, and so is the server when the spare ran on another server: two servers dying at once is
    /// this computer's network. Same rule on Android and Linux.
    /// </summary>
    internal static bool ShouldLeaveServerAfterRestart(bool automatic, bool internetDirect, bool bothPathsDead, bool spareOnOtherServer = false) =>
        automatic && internetDirect && bothPathsDead && !spareOnOtherServer;

    /// <summary>
    /// The transport gets a stall mark after a failed restart only when the internet works outside the
    /// tunnel and it died alone: primary and spare dead together is the server's or the path's fault.
    /// </summary>
    internal static bool MarkTransportAfterRestart(bool internetDirect, bool bothPathsDead) => internetDirect && !bothPathsDead;

    /// <summary>Russian and foreign addresses that accept TCP connections (Yandex, Google, OpenDNS; no Cloudflare, throttled in Russia).</summary>
    // Port 443 only: sing-box's strict route refuses port 53 outside the tunnel ("access denied").
    private static readonly (string Name, IPAddress Address, int Port)[] PathReferences =
    [
        ("yandex-dns", IPAddress.Parse("77.88.8.8"), 443),
        ("yandex", IPAddress.Parse("77.88.55.242"), 443),
        ("opendns", IPAddress.Parse("208.67.222.222"), 443),
        ("google", IPAddress.Parse("8.8.8.8"), 443),
    ];

    /// <summary>
    /// TCP connects outside the tunnel (pinned to the physical adapter) to the server and to
    /// <see cref="PathReferences"/>; logged, so a drop can be told apart afterwards too.
    /// </summary>
    private protected virtual async Task<ColituPathState> DiagnosePathAsync()
    {
        try
        {
            var index = ColituNetwork.PhysicalInterfaceIndex();
            if (index == null)
            {
                // Not pinned (PPPoE, mobile broadband) the connects would go through the dead tunnel.
                return ColituPathState.Reachable;
            }
            var server = await CurrentServerEndpointAsync();
            var serverCheck = server is { } endpoint
                ? ColituLatency.ConnectMsAsync(endpoint.Address, endpoint.Port, index, 3000)
                : Task.FromResult<int?>(null);
            var references = PathReferences.Select(item => ColituLatency.ConnectMsAsync(item.Address, item.Port, index, 3000)).ToArray();
            await Task.WhenAll(references.Append(serverCheck));
            var answers = PathReferences.Select((item, i) => (item.Name, Ms: references[i].Result)).ToList();
            if (server != null)
            {
                answers.Insert(0, ("server", serverCheck.Result));
            }
            LogConnection("Direct path check (outside the tunnel): "
                + string.Join(", ", answers.Select(item => $"{item.Name}={(item.Ms is { } ms ? $"{ms} ms" : "no answer")}")));
            return ClassifyPath(server != null, serverCheck.Result, references.Select(task => task.Result));
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.DiagnosePath", ex);
            return ColituPathState.Reachable;
        }
    }

    /// <summary>
    /// Whether any <see cref="PathReferences"/> address answers outside the tunnel (pinned to the
    /// physical adapter). True when that can't be checked (no physical adapter index).
    /// </summary>
    private static async Task<bool> InternetReachableDirectAsync()
    {
        if (!ColituNetwork.HasPhysicalNetwork())
        {
            return false;
        }
        var index = ColituNetwork.PhysicalInterfaceIndex();
        if (index == null)
        {
            return true;
        }
        var checks = PathReferences.Select(item => ColituLatency.ConnectMsAsync(item.Address, item.Port, index, 2500)).ToList();
        while (checks.Count > 0)
        {
            var done = await Task.WhenAny(checks);
            if (await done != null)
            {
                return true;
            }
            checks.Remove(done);
        }
        return false;
    }

    internal static ColituPathState ClassifyPath(bool serverKnown, int? serverMs, IEnumerable<int?> referenceMs)
    {
        var internet = referenceMs.Any(ms => ms != null) || (serverKnown && serverMs != null);
        if (!internet)
        {
            return ColituPathState.Offline;
        }
        return serverKnown && serverMs == null ? ColituPathState.ServerUnreachable : ColituPathState.Reachable;
    }

    /// <summary>
    /// The current server's address and the TCP port of its transport. Null for Hysteria2: it
    /// is UDP, and it is chosen exactly where TCP to the server may be blocked, so a TCP check
    /// would call a working server unreachable.
    /// </summary>
    private async Task<IPEndPoint?> CurrentServerEndpointAsync()
    {
        var profile = await ConfigHandler.GetDefaultServer(_config);
        if (profile == null || profile.ConfigType == EConfigType.Hysteria2
            || !IPAddress.TryParse(profile.Address, out var address) || !ColituLatency.IsPublic(address))
        {
            return null;
        }
        return profile.Port is > 0 and < 65536 ? new IPEndPoint(address, profile.Port) : null;
    }

    /// <summary>
    /// Restarts the core with the profile it already runs: new connections to the server, the
    /// adapter that carries the internet now, a fresh DNS client. True when traffic flows again
    /// (or when a connect, switch or disconnect took over meanwhile).
    /// </summary>
    /// <param name="quick">
    /// One short check round: after a network change the transport may simply not work on the new
    /// network (a mobile operator blocking it), and the connect that follows a failure picks another.
    /// </param>
    private async Task<bool> TryRestartCoreAsync(string reason, bool quick = false) =>
        await TryRestartCoreOutcomeAsync(reason, quick) != ColituCoreRestartOutcome.Failed;

    /// <summary>
    /// Same as <see cref="TryRestartCoreAsync"/>, but tells a restart that ran apart from one that
    /// was skipped (lock busy, not connected, cancelled): callers that need the new core must not
    /// treat a skip as done.
    /// </summary>
    private async Task<ColituCoreRestartOutcome> TryRestartCoreOutcomeAsync(string reason, bool quick = false)
    {
        if (!await _connectionLock.WaitAsync(0))
        {
            return ColituCoreRestartOutcome.Skipped;
        }
        var token = CancellationToken.None;
        try
        {
            if (Status != ColituVpnStatus.Connected || _userDisconnected)
            {
                return ColituCoreRestartOutcome.Skipped;
            }
            // Disconnect, a server switch and Windows shutting down cancel it like a connect.
            var attempt = _connectCts = new CancellationTokenSource();
            token = attempt.Token;
            if (_userDisconnected)
            {
                // Pressed just before this attempt could be cancelled.
                return ColituCoreRestartOutcome.Skipped;
            }
            SetStatus(ColituVpnStatus.Reconnecting);
            LogConnection($"Restarting the VPN core on the same server ({reason})");
            _lastCoreMessage = null;
            await StopCoreAsync();
            ResetDirectConnections();
            await ReloadCoreAsync(token);
            var probe = quick
                ? await VerifyConnectionActiveAsync(ConnectedServer, 1, token, TimeSpan.FromSeconds(5))
                : await VerifyConnectionActiveAsync(ConnectedServer, 2, token);
            if (token.IsCancellationRequested || _userDisconnected)
            {
                // The user's action, waiting for the lock, takes it from here.
                return ColituCoreRestartOutcome.Skipped;
            }
            if (!probe.Success)
            {
                return ColituCoreRestartOutcome.Failed;
            }
            await SettleCslAsync(ConnectedServer, token);
            _failedChecks = 0;
            _failedDnsChecks = 0;
            SetStatus(ColituVpnStatus.Connected);
            CheckCslStillRunning();
            CheckGeckoStillRunning();
            LogConnection("VPN core restarted; traffic flows again");
            Notice?.Invoke("info.reconnected");
            return ColituCoreRestartOutcome.Restarted;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            LogConnection("VPN core restart cancelled");
            if (_userDisconnected)
            {
                // Windows is shutting down (or the user disconnected): no core may stay behind.
                await StopCoreAsync();
            }
            return ColituCoreRestartOutcome.Skipped;
        }
        catch (Exception ex)
        {
            LogConnection($"VPN core restart failed: {ex.Message}");
            return ColituCoreRestartOutcome.Failed;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>
    /// In TUN mode apps resolve names through the core's DNS (DoH over the tunnel). That
    /// connection can hang while the tunnel itself still carries traffic, and then every app
    /// waits for names. Ask the core's resolver directly; three silences in a row restart the core.
    /// </summary>
    private async Task CheckTunnelDnsAsync()
    {
        if (!_config.TunModeItem.EnableTun)
        {
            return;
        }
        var answered = await ColituNetwork.TunnelDnsAnswersAsync(TimeSpan.FromSeconds(5));
        if (answered == null)
        {
            return;
        }
        if (answered.Value)
        {
            if (!_dnsCheckWorks || _failedDnsChecks > 0)
            {
                LogConnection("Tunnel DNS answers");
            }
            _dnsCheckWorks = true;
            _failedDnsChecks = 0;
            return;
        }
        // Never answered in this session: the check can't reach the resolver here, which says
        // nothing about the apps.
        if (!_dnsCheckWorks || !CanHeal())
        {
            return;
        }
        if (++_failedDnsChecks < 3)
        {
            LogConnection($"Tunnel DNS did not answer ({_failedDnsChecks}/3)");
            return;
        }
        _failedDnsChecks = 0;
        // Per 10 minutes: a restart, then a reconnect; after that only wait, so a resolver that
        // keeps failing can't restart the tunnel every minute.
        var now = DateTimeOffset.UtcNow;
        if (now - _dnsRecoveryWindowStart > TimeSpan.FromMinutes(10))
        {
            _dnsRecoveryWindowStart = now;
            _dnsRecoveries = 0;
        }
        if (++_dnsRecoveries > 2)
        {
            if (_dnsRecoveries == 3)
            {
                LogConnection("Tunnel DNS keeps failing; no further restarts for a while");
            }
            return;
        }
        if (_dnsRecoveries == 1)
        {
            if (!await TryRestartCoreAsync("tunnel DNS stopped answering"))
            {
                if (!_userDisconnected)
                {
                    await OnTunnelLostAsync();
                }
                return;
            }
            // The restart's HTTP probe sends names to the server and never asks this resolver.
            if (_userDisconnected || Status != ColituVpnStatus.Connected
                || await ColituNetwork.TunnelDnsAnswersAsync(TimeSpan.FromSeconds(5)) != false)
            {
                return;
            }
            _dnsRecoveries = 2;
        }
        if (CanHeal())
        {
            LogConnection("Tunnel DNS still does not answer; reconnecting");
            await OnTunnelLostAsync();
        }
    }
}
