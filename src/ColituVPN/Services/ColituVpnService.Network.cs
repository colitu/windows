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
    /// <summary>The access network was replaced: the old client network no longer describes this PC.</summary>
    private void ForgetClientNetwork()
    {
        var old = _session.ClientNetwork;
        if (string.IsNullOrEmpty(old))
        {
            return;
        }
        lock (_sessionGate)
        {
            _session = _session with { ClientNetwork = null };
        }
        SaveState();
        LogConnection($"access network replaced, client network {old} unknown until the next server list");
    }

    private async Task OnNetworkSettledAsync()
    {
        if (KillSwitchHeldAfterFailure && !_userDisconnected && _connectionLock.CurrentCount > 0
            && _hold.TakeNetworkRetry(ColituNetwork.PhysicalNetworkFingerprint()))
        {
            // Fail-closed after a failed connect: a new network (another Wi-Fi, the adapter came
            // back) gets one automatic retry; the internet stays closed until it connects.
            LogConnection("Network changed while the kill switch holds after a failed connect; retrying once");
            try
            {
                await ConnectSavedAsync();
            }
            catch (Exception ex)
            {
                LogConnection($"Retry after the network change failed: {ex.Message}");
            }
            StatusChanged?.Invoke(Status);
            return;
        }
        if (!CanHeal())
        {
            return;
        }
        if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            // A check is running: look again once it is done.
            _networkChangeDebounce?.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
            return;
        }
        try
        {
            var bound = _config.CoreBasicItem.BindInterface;
            var physical = ColituNetwork.PhysicalInterfaceName();
            var network = ColituNetwork.PhysicalNetworkFingerprint();
            var adapterChanged = bound.IsNotEmpty() && physical != null && !string.Equals(physical, bound, StringComparison.OrdinalIgnoreCase);
            // The same adapter on another network (home Wi-Fi to a phone hotspot): the old
            // connections, the tunnel's DNS connection among them, are dead, yet nothing failed
            // yet. Until 2.8.3 the app kept saying "protected" for up to 90 s without names.
            var networkChanged = network != null && _verifiedNetwork != null && !string.Equals(network, _verifiedNetwork, StringComparison.Ordinal);
            if (!CanHeal() || physical == null || (!adapterChanged && !networkChanged))
            {
                return;
            }
            LogConnection(adapterChanged
                ? $"Network changed ({bound} -> {physical}); moving the tunnel to the new adapter"
                : $"Network changed on {physical} (new address or gateway); restarting the tunnel there");
            // Marks from now on belong to the new network. Its ISP (client network) is only learnt at the
            // next server list fetched with the VPN off; until then it is the "unknown network" key, not the old ISP's.
            ForgetClientNetwork();
            _linkKind = null;
            _networkKey = CurrentNetworkKey();
            if (!await TryRestartCoreAsync("network changed", quick: true) && !_userDisconnected)
            {
                _pendingDropReason = "network_change";
                await OnTunnelLostAsync();
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.NetworkChanged", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    /// <param name="fresh">Ask the panel for settings first: the server itself is unreachable, so the cached ones point at it.</param>
    private async Task OnTunnelLostAsync(bool fresh = false)
    {
        if (_userDisconnected)
        {
            return;
        }
        var dropReason = _pendingDropReason ?? "other";
        _pendingDropReason = null;
        NoteDrop(dropReason);
        if (Preferences.KillSwitchEnabled && await EngageKillSwitchAsync("tunnel lost"))
        {
            Notice?.Invoke("info.killSwitch");
        }
        await AutoReconnectAsync(fresh);
    }

    private async Task VerifyAfterResumeAsync()
    {
        // Not a fixed delay: a slow Wi-Fi that joins late would make the tunnel look dead and be rebuilt for nothing.
        var sinceWake = Stopwatch.StartNew();
        TimeSpan? upSince = null;
        while (true)
        {
            var networkUp = ColituNetwork.HasPhysicalNetwork() && ColituNetwork.HasDefaultRoute();
            upSince = networkUp ? upSince ?? sinceWake.Elapsed : null;
            if (ColituResumeWait.ShouldCheck(sinceWake.Elapsed, upSince is { } since ? sinceWake.Elapsed - since : null) || _userDisconnected)
            {
                if (!networkUp)
                {
                    LogConnection($"Resume: the network is still not up after {sinceWake.Elapsed.TotalSeconds:0} s; checking the tunnel anyway");
                }
                break;
            }
            await Task.Delay(ColituResumeWait.PollInterval);
        }
        await CheckAfterResumeAsync(sinceWake);
    }

    private protected async Task CheckAfterResumeAsync(Stopwatch sinceWake)
    {
        // One check at a time with the watchdog, or both could start a reconnect. The check that runs
        // may have started before the sleep and count one miss only: wait for it, then look.
        while (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            if (!CanHeal() || sinceWake.Elapsed > TimeSpan.FromMinutes(2))
            {
                return;
            }
            await PauseAsync(TimeSpan.FromMilliseconds(500));
        }
        try
        {
            if (!CanHeal())
            {
                return;
            }
            var tunnel = ConnectedAt;
            var probe = await ProbeAfterResumeAsync();
            // The answer is about the tunnel that was checked, not about one the user got meanwhile.
            if (!probe.Success && CanHeal() && ConnectedAt == tunnel)
            {
                // Connections to the server died while the computer slept.
                await RecoverTunnelAsync($"Tunnel check after resume failed: {probe.Detail}", dropReason: ColituAcSpec.ResumeReason);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.VerifyAfterResume", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    private protected virtual Task<ColituTrafficProbeResult> ProbeAfterResumeAsync()
    {
        var (port, credentials) = TunnelCheckTarget();
        return ProbeThroughLocalProxyAsync(port, credentials: credentials);
    }

    /// <summary>The tunnel is back after a recovery: recovery_ms, and a protocol switch when another transport carries it now.</summary>
    private void FinishRecovery(string? transportBefore)
    {
        CompleteRecovery(true);
        if (transportBefore != null && _activeTransport != null
            && !string.Equals(transportBefore, _activeTransport, StringComparison.OrdinalIgnoreCase))
        {
            NoteProtocolSwitch(transportBefore, _activeTransport, true);
        }
    }

    private async Task AutoReconnectAsync(bool fresh = false)
    {
        if (Interlocked.Exchange(ref _autoReconnectBusy, 1) == 1)
        {
            return;
        }
        _autoReconnecting = true;
        var transportBefore = _activeTransport;
        StartRecovery(null);
        try
        {
            for (var attempt = 1; attempt <= 3 && !_userDisconnected; attempt++)
            {
                try
                {
                    // First quickly (cached settings if the panel is slow); then fresh ones from the panel.
                    await ReconnectAsync(quick: attempt == 1 && !fresh);
                    if (Status == ColituVpnStatus.Connected)
                    {
                        Notice?.Invoke("info.reconnected");
                        FinishRecovery(transportBefore);
                    }
                    return;
                }
                catch (ColituPlanRequiredException)
                {
                    // Nothing to reconnect to until the plan is renewed: don't keep the internet closed.
                    await ReleaseKillSwitchAsync("no active plan");
                    Notice?.Invoke("err.noPlan");
                    return;
                }
                catch (ColituDevicePausedException)
                {
                    // Another device took this plan's place: no reconnect until the user decides.
                    _userDisconnected = true;
                    Notice?.Invoke("paused.notice");
                    return;
                }
                catch (Exception ex)
                {
                    LogConnection($"Automatic reconnect attempt {attempt} failed: {ex.Message}");
                    await PauseAsync(TimeSpan.FromSeconds(attempt * 3));
                    if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting || _connectionLock.CurrentCount == 0)
                    {
                        // The user connected (or is connecting) meanwhile: the next attempt would cancel
                        // that connect or tear the new tunnel down.
                        LogConnection("Automatic reconnect stopped: a connect started meanwhile");
                        return;
                    }
                }
            }

            if (_userDisconnected)
            {
                return;
            }

            CompleteRecovery(false);
            LastError = Loc.I["err.reconnectFailed"];
            SetStatus(ColituVpnStatus.Error);
            Notice?.Invoke("err.reconnectFailed");

            // With the kill switch holding the connection closed, keep retrying in
            // the background so the internet returns as soon as the VPN can. "Best server" moves
            // on each time: the servers that failed are penalized on this network and rank last
            // (the oldest penalty first), so the retries walk down the list instead of hitting
            // the same node every 20 s. A server the user picked stays the target.
            while (!_userDisconnected && KillSwitchEngaged && Status == ColituVpnStatus.Error)
            {
                await PauseAsync(TimeSpan.FromSeconds(20));
                if (_userDisconnected || !KillSwitchEngaged || Status != ColituVpnStatus.Error || _connectionLock.CurrentCount == 0)
                {
                    continue;
                }
                try
                {
                    await ReconnectAsync();
                    if (Status == ColituVpnStatus.Connected)
                    {
                        Notice?.Invoke("info.reconnected");
                    }
                    return;
                }
                catch (ColituPlanRequiredException)
                {
                    await ReleaseKillSwitchAsync("no active plan");
                    Notice?.Invoke("err.noPlan");
                    return;
                }
                catch (ColituDevicePausedException)
                {
                    _userDisconnected = true;
                    Notice?.Invoke("paused.notice");
                    return;
                }
                catch (Exception ex)
                {
                    LogConnection($"Background reconnect failed: {ex.Message}");
                    if (!_userDisconnected)
                    {
                        SetStatus(ColituVpnStatus.Error);
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _autoReconnectBusy, 0);
            _autoReconnecting = false;
        }
    }
}
