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
    // ── Health watch: keep the tunnel working ──────────────────────────────
    private void StartWatchdog()
    {
        // Every second: cheap (is the core running?); the traffic checks keep their own pace.
        _watchdog = new Timer(_ => _ = WatchdogTickAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume && Status == ColituVpnStatus.Connected)
            {
                _ = VerifyAfterResumeAsync();
            }
        };
        // Wi-Fi ↔ Ethernet, another Wi-Fi network, a USB modem: the core stays bound to the adapter
        // it started on and keeps sending into the old one. Windows raises several events per change
        // (our own TUN adapter too), so act once things have settled.
        _networkChangeDebounce = new Timer(_ => _ = OnNetworkSettledAsync(), null, Timeout.Infinite, Timeout.Infinite);
        NetworkChange.NetworkAddressChanged += (_, _) => _networkChangeDebounce?.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
    }

    internal async Task WatchdogTickAsync()
    {
        // The timer fires every second while a probe can take up to 14 s: one tick at a time,
        // or two overlapping ticks would both start an automatic reconnect.
        if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            return;
        }
        try
        {
            await WatchdogCheckAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.Watchdog", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    /// <summary>A connected tunnel nobody else is changing right now.</summary>
    private bool CanHeal() => Status == ColituVpnStatus.Connected && _connectionLock.CurrentCount > 0 && !_autoReconnecting && !_userDisconnected;

    private async Task WatchdogCheckAsync()
    {
        if (!CanHeal())
        {
            return;
        }
        // Both processes: with Xray behind a sing-box TUN front, the front can die while Xray
        // (and every probe through its loopback inbound) keeps answering, and the TUN routes
        // that kept traffic in the tunnel are gone. OnCoreExited may have skipped it while a
        // check was running, so the tick looks for it too.
        if (!CoreAlive)
        {
            await RecoverTunnelAsync("VPN core stopped unexpectedly", coreStopped: true);
            return;
        }

        await WatchTrafficAsync(Environment.TickCount64);
    }

    /// <summary>The core (and its TUN front, when there is one) runs.</summary>
    private protected virtual bool CoreAlive => CoreManager.Instance.IsCoreRunning && !CoreManager.Instance.HasPreCoreExited;

    private bool CanWatch() => CanHeal();

    /// <summary>detection_ms: from the first missed round of an outage to the watcher's verdict that the path is dead.</summary>
    private void TrackDetection(bool missWhileOnline, bool healthy, ColituWatchAction action, long roundStarted)
    {
        if (healthy)
        {
            _firstMissTick = 0;
            _lastDetectMs = null;
            return;
        }
        if (missWhileOnline && _firstMissTick == 0)
        {
            _firstMissTick = roundStarted;
        }
        if (action is ColituWatchAction.PrimaryDead or ColituWatchAction.Reconnect or ColituWatchAction.SpareCarries && _firstMissTick > 0)
        {
            var detected = Environment.TickCount64 - _firstMissTick;
            ColituInsights.Instance.Observe("detection_ms", detected);
            _lastDetectMs = (int)Math.Clamp(detected, 0, ColituAcSpec.MaxMs);
            _firstMissTick = -1;
        }
    }

    private protected async Task OnWatchHealthyAsync(long now)
    {
        _failedChecks = 0;
        _offlineVerdicts = 0;
        _offlineNoticeShown = false;
        _waitingForNetwork = false;
        if (await CheckAdBlockDnsAsync(now))
        {
            return;
        }
        // Every 30 s, and on every check while the resolver is silent.
        if (_failedDnsChecks > 0 || now - _lastDnsCheckAt >= 30_000)
        {
            _lastDnsCheckAt = now;
            await CheckTunnelDnsAsync();
        }
    }

    /// <summary>
    /// Ad blocking on: are its DoH servers still answering through the tunnel? Three silent checks
    /// pause it and the core is rebuilt with normal DNS, so a dead resolver no longer takes every name
    /// lookup (and so the whole internet) down; a recheck every 10 minutes brings it back. True when
    /// the core was rebuilt (the tick ends there).
    /// </summary>
    private async Task<bool> CheckAdBlockDnsAsync(long now)
    {
        var preferences = Preferences;
        var health = ColituAdBlock.Health;
        if (!preferences.AdBlockEnabled || !AdBlockAvailable || !health.Due(now))
        {
            return false;
        }
        var (port, credentials) = TunnelCheckTarget();
        var answered = await AdBlockDnsAnswersAsync(port, credentials);
        if (!CanHeal())
        {
            return false;
        }
        var change = health.Record(answered, Environment.TickCount64);
        if (change == ColituAdBlockChange.None)
        {
            if (!answered && !health.Paused)
            {
                LogConnection($"Ad-blocking DNS did not answer ({health.Misses}/{ColituAdBlockHealth.MissesToPause})");
            }
            return false;
        }
        var paused = change == ColituAdBlockChange.Paused;
        LogConnection(paused
            ? "Ad-blocking DNS servers do not answer; ad blocking paused, normal DNS until they are back"
            : "Ad-blocking DNS servers answer again; ad blocking back on");
        await ApplyRuntimePreferencesAsync(preferences);
        if (!await TryRestartCoreAsync(paused ? "ad-blocking DNS paused" : "ad-blocking DNS back"))
        {
            // Without this nobody looked at the tunnel again: "Reconnecting" for ever.
            await OnTunnelLostAsync();
        }
        Notice?.Invoke(paused ? "warn.adBlockPaused" : "info.adBlockBack");
        return true;
    }

    private protected virtual Task<bool> AdBlockDnsAnswersAsync(int port, NetworkCredential? credentials) =>
        ColituAdBlock.AnyServerAnswersAsync(ColituAdBlockDohServers, port, credentials, TimeSpan.FromSeconds(6));

    private Task OnWatchOfflineAsync()
    {
        if (!_offlineNoticeShown)
        {
            _offlineNoticeShown = true;
            LogConnection("No internet outside the tunnel either; keeping the tunnel and waiting for the connection to return");
            Notice?.Invoke("warn.noInternet");
        }
        return Task.CompletedTask;
    }

    /// <summary>3 misses, no spare: Hysteria2 switches transport; TCP restarts the core, then reconnects.</summary>
    private async Task OnWatchPrimaryDeadAsync(string detail)
    {
        if (_activeTransport == "hysteria2")
        {
            await OnHysteriaStalledAsync(detail);
            return;
        }
        await RecoverTunnelAsync($"tunnel carries no traffic: {detail}", deferAs: ColituWatchAction.PrimaryDead);
    }

    private async Task OnWatchReconnectAsync(string detail)
    {
        if (_watch.SpareDeadUnreplaced)
        {
            LogConnection($"The primary misses behind a dead spare ({detail}); reconnecting");
            await OnTunnelLostAsync(fresh: true);
            return;
        }
        // A spare on another server dying at the same time points at this computer's network
        // (or a frozen app), not at the primary's server: it is kept.
        var spareOnOtherServer = _sparePlan is { NextServerId.Length: > 0 } plan
            && !string.Equals(plan.NextServerId, ConnectedServer?.Id, StringComparison.OrdinalIgnoreCase);
        await RecoverTunnelAsync($"both paths carry no traffic: {detail}", deferAs: ColituWatchAction.Reconnect, spareOnOtherServer: spareOnOtherServer);
    }

    private async Task AllowSpareServerAsync(ColituSpareServer spare)
    {
        _killSwitchServers ??= [];
        _killSwitchServers.AddRange(spare.Items.Select(item => (item.Item.Address ?? "", item.Item.Port, item.Protocol)));
        _killSwitchPortHopping |= spare.Items.Any(item => UsesPortHopping(item.Item));
        if (KillSwitchEngaged)
        {
            await ApplyKillSwitchForConnectedTunnelAsync();
        }
    }

    private Task<bool> ReloadCoreForSpareAsync(string reason) => TryRestartCoreAsync(reason);



    // ── Adaptive Connect 2.0: mid-session watcher, spare probe, spare swap ──
    /// <summary>A check through a working tunnel answers in well under a second; 3 s is a miss.</summary>
    private static readonly TimeSpan WatchProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Every 5 s for the first 90 s after the connect, then every 30 s (every transport). With a spare
    /// the primary alone (colitu-verify) and the normal path are checked at once; see <see cref="ColituTunnelWatch"/>.
    /// Between the rounds the spare's own health is probed and a replacement swapped in when quiet.
    /// </summary>
    private protected virtual async Task WatchTrafficAsync(long now)
    {
        SampleTraffic(now);
        var sinceConnect = ConnectedAt is { } at ? DateTimeOffset.Now - at : TimeSpan.Zero;
        if (now - _lastTrafficCheckAt < (long)ColituTunnelWatch.Interval(sinceConnect, _watch.Confirming).TotalMilliseconds)
        {
            await WatchSpareAsync(now);
            return;
        }
        _lastTrafficCheckAt = now;
        var roundStarted = Environment.TickCount64;
        var (port, credentials) = TunnelCheckTarget();
        var verify = _verifyInbound;
        var normalTask = ProbeThroughLocalProxyAsync(port, 1, roundTimeout: WatchProbeTimeout, credentials: credentials);
        var primaryTask = verify == null ? null
            : ProbeThroughLocalProxyAsync(verify.Port, 1, roundTimeout: WatchProbeTimeout, credentials: new NetworkCredential(verify.User, verify.Password));
        var normal = await normalTask;
        var primary = primaryTask == null ? null : await primaryTask;
        if (!CanWatch())
        {
            return;
        }
        var miss = !normal.Success || primary is { Success: false };
        var online = !miss || await InternetReachableDirectAsync();
        if (!CanWatch())
        {
            return;
        }
        var action = _watch.Round(primary?.Success, normal.Success, online);
        TrackDetection(miss && online, !miss, action, roundStarted);
        var detail = primary is { Success: false } ? primary.Detail : normal.Detail;
        if (miss && action == ColituWatchAction.None)
        {
            LogConnection($"Tunnel check missed (primary {(primary == null ? "-" : primary.Success ? "ok" : "miss")} {_watch.PrimaryMisses}/{ColituTunnelWatch.MissesForDead}, normal {(normal.Success ? "ok" : "miss")} {_watch.NormalMisses}/{ColituTunnelWatch.MissesForDead}): {detail}");
        }
        switch (action)
        {
            case ColituWatchAction.None:
                if (normal.Success)
                {
                    await OnWatchHealthyAsync(now);
                }
                return;
            case ColituWatchAction.Offline:
                await OnWatchOfflineAsync();
                return;
            case ColituWatchAction.SpareCarries:
                OnSpareCarries();
                return;
            case ColituWatchAction.PrimaryDead:
                await OnWatchPrimaryDeadAsync(detail);
                return;
            case ColituWatchAction.Reconnect:
                await OnWatchReconnectAsync(detail);
                return;
        }
    }

    private void SampleTraffic(long now)
    {
        var bytes = ColituNetwork.PhysicalBytes();
        if (bytes < 0)
        {
            return;
        }
        _trafficSamples.Enqueue((now, bytes));
        while (_trafficSamples.Count > 0 && now - _trafficSamples.Peek().Tick > 15_000)
        {
            _trafficSamples.Dequeue();
        }
    }

    /// <summary>Bytes over the physical adapter in the last 10 s; -1 when unknown (counts as quiet).</summary>
    private long TrafficInWindow()
    {
        var samples = _trafficSamples.ToArray();
        if (samples.Length < 2)
        {
            return -1;
        }
        var latest = samples[^1];
        var start = samples.LastOrDefault(sample => latest.Tick - sample.Tick >= (long)ColituSpareHealth.QuietWindow.TotalMilliseconds, samples[0]);
        return Math.Max(0, latest.Bytes - start.Bytes);
    }

    private const int HysteriaStallChecks = ColituTunnelWatch.MissesForDead;
    private static readonly TimeSpan TransportSwitchMinInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Hysteria2 stopped carrying traffic in the middle of a session (Russian mobile networks
    /// throttle long-lived UDP flows). With the internet still there, the transport is demoted on
    /// this server and network for 6 hours and the same server is reconnected with the next transport,
    /// silently (one log line, no notice), at most once a minute. Without internet the usual
    /// recovery decides (it tells the user and waits).
    /// </summary>
    private async Task OnHysteriaStalledAsync(string detail)
    {
        if (!await InternetReachableDirectAsync())
        {
            await RecoverTunnelAsync($"tunnel carries no traffic: {detail}");
            return;
        }
        if (!CanHeal() || !ShouldSwitchTransport(_lastTransportSwitch, DateTimeOffset.UtcNow))
        {
            // Switched less than a minute ago: the verdict stays (one miss short), so the switch
            // happens as soon as the gap ends instead of after three more misses.
            _watch.Defer(ColituWatchAction.PrimaryDead);
            return;
        }
        _lastTransportSwitch = DateTimeOffset.UtcNow;
        var server = ConnectedServer;
        var shortMark = _adaptive.MarkMidSessionStall(_networkKey, server?.Id, "hysteria2", DateTimeOffset.UtcNow, provisional: false);
        SaveState();
        LogConnection($"Hysteria2 stalled mid-session ({HysteriaStallChecks} checks, last: {detail}); demoted on this server and network for {(shortMark ? "90 s (proven here: short penalty)" : "6 hours")}, switching to the next transport");
        await SwitchTransportAsync(server, detail);
    }

    /// <summary>At most one automatic transport switch per <see cref="TransportSwitchMinInterval"/>.</summary>
    internal static bool ShouldSwitchTransport(DateTimeOffset? lastSwitch, DateTimeOffset now) =>
        lastSwitch == null || now - lastSwitch.Value >= TransportSwitchMinInterval;
}
