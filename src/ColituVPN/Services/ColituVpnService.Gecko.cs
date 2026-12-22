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
    // ── ColituGecko (its own protocol, ColituGecko) ────────────────────────
    /// <summary>The panel's last answer about Gecko (<see cref="ColituGeckoOffer.Unknown"/> before the first one).</summary>
    public ColituGeckoOffer GeckoOffer => _geckoConfig?.Offer ?? ColituGeckoOffer.Unknown;

    /// <summary>Raised when <see cref="GeckoOffer"/> may have changed (the protocol menu and chip follow it).</summary>
    public event Action? GeckoOfferChanged;

    /// <summary>Connected over the Gecko-only profile: the home card shows ColituGecko and the automatic exit.</summary>
    public bool ConnectedOverGecko => Status == ColituVpnStatus.Connected && _geckoOnly
        && string.Equals(_activeTransport, ColituGeckoRules.Protocol, StringComparison.Ordinal);

    /// <summary>The protocol menu's pick is ColituGecko and counts (not on a Whitelist row, not when the panel does not offer it).</summary>
    public bool GeckoPicked => ColituConnectSteps.GeckoPicked(Preferences.PreferredTransport, WhitelistSelected, GeckoOffer);

    /// <summary>
    /// <c>GET /gecko/config</c> in the background, never waited for here: a slow or unreachable panel
    /// (whitelist, blocked network) must not delay a connect that does not need Gecko. The Gecko step
    /// waits for it (at most <see cref="ColituGeckoRules.ConfigWait"/>) when nothing is cached.
    /// </summary>
    private void StartGeckoConfigFetch(CancellationToken token)
    {
        if (_geckoFetch is { IsCompleted: false })
        {
            return;
        }
        _geckoFetch = Task.Run(async () =>
        {
            try
            {
                var result = await LoadGeckoConfigAsync(token);
                Interlocked.Exchange(ref _geckoRefreshedAt, Environment.TickCount64);
                return result;
            }
            catch (OperationCanceledException)
            {
                return new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.StartGeckoConfigFetch", ex);
                return new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
            }
        });
    }

    /// <summary>
    /// The configuration for the Gecko step: the answer to the request in flight (started at the connect,
    /// or now when nothing is cached) within <see cref="ColituGeckoRules.ConfigWait"/>, else the cached one.
    /// </summary>
    private async Task<ColituGeckoConfigResult?> GeckoConfigForStepAsync(CancellationToken token)
    {
        if (_geckoFetch is not { IsCompleted: false } && _geckoConfig?.Signed == null)
        {
            StartGeckoConfigFetch(token);
        }
        if (_geckoFetch is { IsCompleted: false } fetch)
        {
            try
            {
                await fetch.WaitAsync(ColituGeckoRules.ConfigWait, token);
            }
            catch (TimeoutException)
            {
                LogConnection($"ColituGecko: no configuration within {ColituGeckoRules.ConfigWait.TotalSeconds:0} s");
            }
        }
        return _geckoConfig;
    }

    /// <summary>Asks the panel; keeps the answer in memory (offered or not even when the request failed: unknown).</summary>
    /// <param name="running">For the gecko-client that runs: bound to the key it was started with (none, if it has none).</param>
    internal async Task<ColituGeckoConfigResult> LoadGeckoConfigAsync(CancellationToken token, bool running = false)
    {
        var account = ColituGeckoStore.Instance.Account;
        ColituGeckoConfigResult result;
        try
        {
            var deviceKey = running ? ColituGecko.Instance.DeviceKey
                : ColituGeckoStore.Instance.DeviceKeyOr(() => ColituGeckoStore.MakeKey(ColituGecko.ExecutablePath))?.Public;
            result = await AskGeckoConfigAsync(deviceKey, token).WaitAsync(TimeSpan.FromSeconds(8), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Type only: a message could quote the answer.
            LogConnection($"ColituGecko: settings request failed ({ex.GetType().Name})");
            result = new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
        }
        if (account != ColituGeckoStore.Instance.Account)
        {
            // Asked for an account that left meanwhile.
            return new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
        }
        if (result.Offer == ColituGeckoOffer.Offered)
        {
            ColituGeckoReports.Instance.Resume();
        }
        var before = GeckoOffer;
        // An unknown answer keeps what the last real one said about the offer (and a configuration it brought).
        _geckoConfig = result.Offer == ColituGeckoOffer.Unknown && _geckoConfig is { } last
            ? last.Signed != null ? last : new ColituGeckoConfigResult(last.Offer == ColituGeckoOffer.NotOffered ? ColituGeckoOffer.NotOffered : ColituGeckoOffer.Unavailable, null)
            : result;
        if (account != ColituGeckoStore.Instance.Account)
        {
            // The account left between the check above and here.
            _geckoConfig = null;
            return new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
        }
        LogConnection($"ColituGecko: panel answered {result.Offer}{(result.Reason != null ? $" ({result.Reason})" : "")}");
        if (before != GeckoOffer)
        {
            GeckoOfferChanged?.Invoke();
        }
        return result;
    }

    private protected virtual Task<ColituGeckoConfigResult> AskGeckoConfigAsync(string? deviceKey, CancellationToken token) =>
        ColituApiClient.Instance.GetGeckoConfigAsync(deviceKey, token);

    /// <summary>The account left: its configuration and offer go, and the next account is asked about anew.</summary>
    internal void OnGeckoAccountForgotten()
    {
        _geckoConfig = null;
        _geckoFetch = null;
        Interlocked.Exchange(ref _geckoOfferChecked, 0);
        GeckoOfferChanged?.Invoke();
    }

    /// <summary>
    /// Once per app run, when the server list comes and nothing was asked yet: the offer decides
    /// whether the protocol menu shows ColituGecko before the first connect.
    /// </summary>
    private void CheckGeckoOfferInBackground()
    {
        if (_geckoConfig != null || Interlocked.Exchange(ref _geckoOfferChecked, 1) != 0)
        {
            return;
        }
        StartGeckoConfigFetch(CancellationToken.None);
    }

    /// <summary>
    /// The kill switch, as it will be armed for this connection, lets the cores reach only the VPN
    /// servers' addresses (gecko-client is permitted like the cores, so the Gecko servers would be blocked).
    /// </summary>
    private bool KillSwitchPinsCores()
    {
        var preferences = Preferences;
        if (!preferences.KillSwitchEnabled)
        {
            return false;
        }
        var directRouting = _killSwitchServers != null && RussianSitesDirect();
        var arm = BuildKillSwitchArm(preferences, EffectiveTunMode, _killSwitchServers, directRouting, BootstrapResolvers,
            keepAfterReboot: false, portHopping: _killSwitchPortHopping);
        return arm.CoreAccess != Colitu.KillSwitch.KsProtocol.CoreAccessFull;
    }

    /// <summary>Gecko for the core about to start: only for the Gecko-only profile of a Gecko step (a fresh SOCKS account per start).</summary>
    private ColituGeckoPlan? PlanGecko(ProfileItem profile)
    {
        if (!_geckoOnly || !string.Equals(profile.IndexId, ColituGeckoRules.ProfileIndexId, StringComparison.Ordinal))
        {
            return null;
        }
        // gecko-client's SOCKS port takes a per-run account: only the core may use it.
        var socks = ColituWarmSpare.NewVerifyInbound();
        return new ColituGeckoPlan(profile.IndexId, socks.Port, socks.User, socks.Password, Path.GetFullPath(ColituGecko.ExecutablePath));
    }

    /// <summary>
    /// The Gecko stage of <see cref="PostProcessConfig"/>: the main core's config becomes the Gecko-only
    /// profile; every sing-box config that runs the TUN adapter (also the front of an Xray tunnel) sends
    /// gecko-client's own connections direct. Without a plan the config is returned as it is.
    /// </summary>
    private string ApplyGecko(CoreConfigContext context, string json)
    {
        var plan = _geckoPlan;
        if (plan == null)
        {
            return json;
        }
        var singBox = context.RunCoreType == ECoreType.sing_box;
        try
        {
            if (string.Equals(context.Node?.IndexId, plan.PrimaryIndexId, StringComparison.Ordinal))
            {
                if (ColituGeckoRules.ApplyOnly(json, singBox, plan) is { } applied)
                {
                    _geckoApplied = true;
                    _geckoDirectRule |= singBox && ColituGeckoRules.HasDirectRules(applied, plan.ClientPath);
                    return applied;
                }
                _geckoFailure = $"the {context.RunCoreType} config could not take the Gecko-only profile";
                LogConnection($"ColituGecko: {_geckoFailure}");
                return json;
            }
            if (singBox && context.IsTunEnabled)
            {
                if (ColituGeckoRules.AddSidecarDirectRules(json, plan.ClientPath) is { } front)
                {
                    _geckoDirectRule |= ColituGeckoRules.HasDirectRules(front, plan.ClientPath);
                    return front;
                }
                // gecko-client's connections would loop into the TUN.
                _geckoFailure = "gecko-client's direct rule could not be added to the TUN config";
                LogConnection($"ColituGecko: {_geckoFailure}");
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyGecko", ex);
        }
        return json;
    }

    /// <summary>
    /// Starts gecko-client for a Gecko-only core and waits for its session (at most
    /// <see cref="ColituGeckoRules.ReadyDeadline"/>). Nothing to do for any other core. Throws when
    /// gecko-client cannot carry the connection: the Gecko step (or the restart) then fails.
    /// </summary>
    private async Task StartGeckoAsync(bool tun, CancellationToken token)
    {
        if (_geckoPlan is not { } plan)
        {
            return;
        }
        if (!_geckoApplied)
        {
            _geckoFailure ??= "the core config did not take the Gecko-only profile";
        }
        else if (tun && !_geckoDirectRule)
        {
            // No config that runs the TUN adapter sends gecko-client direct: its traffic would loop.
            _geckoFailure ??= "no TUN config took gecko-client's direct rule";
        }
        // Read once: signing out drops it at any moment.
        var signed = _geckoConfig?.Signed;
        if (_geckoFailure == null && signed == null)
        {
            _geckoFailure = "Gecko settings unavailable";
        }
        var deviceKey = ColituGeckoStore.Instance.DeviceKey;
        if (_geckoFailure == null && signed?.DeviceKey is { } bound && bound != deviceKey?.Public)
        {
            // Its tickets open nothing without that key: asked for again at the next connect.
            _geckoConfig = null;
            _geckoFailure = "the Gecko settings belong to a key this computer no longer has";
        }
        if (_geckoFailure is { } failure)
        {
            throw new InvalidOperationException($"ColituGecko: {failure}");
        }
        try
        {
            _geckoRun = ColituGecko.Instance.Start(new ColituGeckoLaunch(plan.SocksPort, plan.SocksUser, plan.SocksPassword), signed!,
                new ColituGeckoFloor(Preferences.GeckoMinIssued, Preferences.GeckoSkinRevs), LogConnection,
                deviceKey, _networkKey);
        }
        catch (Exception ex)
        {
            ColituGecko.Instance.Stop();
            _geckoRun = null;
            _geckoFailure = $"gecko-client could not start ({ex.GetType().Name})";
            throw new InvalidOperationException($"ColituGecko: {_geckoFailure}");
        }
        var verdict = await _geckoRun.Ready.WaitAsync(token);
        if (verdict.Length > 0)
        {
            _geckoFailure = verdict;
            _geckoRun = null;
            ColituGecko.Instance.Stop();
            throw new InvalidOperationException($"ColituGecko: {verdict}");
        }
        LogConnection("ColituGecko: session up");
    }

    /// <summary>
    /// The Gecko step of a connect (once per connect): the Gecko-only profile, checked like any other
    /// connection. True when it carries traffic. Skipped (false) when the panel does not offer it, no
    /// configuration comes within 6 s, gecko-client is missing, the kill switch would block it, or (not
    /// on a manual pick) the network is cooling down after a failure. A failure starts the cool-down.
    /// <paramref name="manual"/>: the user picked ColituGecko; a skip or a failure throws the normal
    /// connect error instead (no silent switch to another protocol).
    /// </summary>
    private protected virtual async Task<bool> TryGeckoStepAsync(bool manual, string why, CancellationToken token)
    {
        if (_geckoTriedThisConnect)
        {
            return false;
        }
        _geckoTriedThisConnect = true;
        var watch = Stopwatch.StartNew();
        var config = await GeckoConfigForStepAsync(token);
        token.ThrowIfCancellationRequested();
        // Gecko picks its exit itself: the cores (and gecko-client with them) may reach anything.
        var serversBefore = _killSwitchServers;
        var hoppingBefore = _killSwitchPortHopping;
        _killSwitchServers = [];
        _killSwitchPortHopping = false;
        var reason = ColituGeckoRules.OffReason(ColituGeckoRules.EffectiveOffer(config), File.Exists(ColituGecko.ExecutablePath), KillSwitchPinsCores(),
            _geckoCooldown.Active(_networkKey, DateTimeOffset.UtcNow), manual);
        if (reason != null)
        {
            _killSwitchServers = serversBefore;
            _killSwitchPortHopping = hoppingBefore;
            LogConnection($"ColituGecko: step skipped ({reason}; {why})");
            JournalGeckoStep(manual, why, ok: false, reason, watch.ElapsedMilliseconds, skipped: true);
            if (manual)
            {
                throw new ColituConnectException(Loc.I["err.geckoUnavailable"]);
            }
            return false;
        }
        LogConnection($"ColituGecko: Gecko-only connection ({why})");
        ConnectStage = "connect.gecko";
        StatusChanged?.Invoke(Status);
        UseGeckoOnly();
        _geckoFailure = null;
        _attemptProtocol = ColituGeckoRules.Protocol;
        _attemptNodeId = null;
        try
        {
            await StopCoreAsync();
            _sparePlan = null;
            _spareServer = null;
            _pendingSpare = null;
            _cslConfig = null;
            _currentProfiles = [];
            var profile = ColituGeckoRules.Profile(ColituSubId, ColituWarmSpare.NewVerifyInbound().Port);
            await ConfigHandler.AddSocksServer(_config, profile);
            if (await ConfigHandler.SetDefaultServerIndex(_config, ColituGeckoRules.ProfileIndexId) != 0)
            {
                throw new InvalidOperationException("The ColituGecko profile could not be selected.");
            }
            await PrepareConnectionModeAsync(null);
            if (Preferences.KillSwitchEnabled && !await EngageKillSwitchAsync(EffectiveTunMode ? "TUN connecting, ColituGecko" : "proxy connecting, ColituGecko") && EffectiveTunMode)
            {
                _config.TunModeItem.StrictRoute = true;
            }
            await ReloadCoreAsync(token);
            var probe = await VerifyConnectionActiveAsync(null, 2, token, TimeSpan.FromSeconds(6));
            if (!probe.Success)
            {
                throw new ColituConnectException(Loc.I["err.gecko"]);
            }
            _activeTransport = ColituGeckoRules.Protocol;
            _geckoCooldown.Succeeded(_networkKey);
            LogConnection($"ColituGecko: connected in {watch.ElapsedMilliseconds} ms (automatic exit)");
            JournalGeckoStep(manual, why, ok: true, null, watch.ElapsedMilliseconds);
            return true;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
        {
            _geckoOnly = false;
            _geckoRun = null;
            _geckoPlan = null;
            _killSwitchServers = serversBefore;
            _killSwitchPortHopping = hoppingBefore;
            await StopCoreAsync();
            _geckoCooldown.Failed(_networkKey, DateTimeOffset.UtcNow);
            var failure = _geckoFailure ?? ex.Message;
            LogConnection($"ColituGecko: failed ({failure}); cool-down {ColituGeckoRules.CoolDown.TotalMinutes:0} min for automatic connects on this network");
            JournalGeckoStep(manual, why, ok: false, failure, watch.ElapsedMilliseconds);
            if (manual)
            {
                throw ex as ColituConnectException ?? new ColituConnectException(Loc.I["err.gecko"], ex);
            }
            return false;
        }
    }

    /// <summary>From here on this connect runs the Gecko-only profile.</summary>
    private protected void UseGeckoOnly() => _geckoOnly = true;

    /// <summary>The Adaptive Connect journal records the Gecko step like the other steps (name <c>gecko</c>).</summary>
    private void JournalGeckoStep(bool manual, string why, bool ok, string? reason, long ms, bool skipped = false)
    {
        try
        {
            ColituEngineJournal.Instance.Add(ColituEngineJournal.Gecko, new
            {
                manual,
                why,
                ok,
                skipped,
                // Reasons are the app's own words (no configuration, no server name).
                reason,
                ms
            });
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituVpnService.JournalGeckoStep: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// gecko-client of a Gecko-only connection exited: nothing carries the traffic, so the Gecko-only
    /// core is started again; if that fails the connection is set up again (Adaptive Connect or the pick).
    /// </summary>
    private protected void OnGeckoExited(string reason)
    {
        if (Status != ColituVpnStatus.Connected || _userDisconnected || !_geckoOnly)
        {
            // A connect or restart in progress settles Gecko itself (and checks it once connected).
            return;
        }
        _geckoRun = null;
        LogConnection($"ColituGecko: {reason}; starting it again");
        _ = Task.Run(async () =>
        {
            try
            {
                // Another restart may hold the connection lock (this one is skipped then): try again
                // until a gecko-client runs or the connection is no longer this one.
                for (var attempt = 0; attempt < 5 && _geckoRun == null && _geckoOnly && Status == ColituVpnStatus.Connected && !_userDisconnected; attempt++)
                {
                    var outcome = await TryRestartCoreOutcomeAsync("ColituGecko restart", quick: true);
                    if (outcome == ColituCoreRestartOutcome.Restarted)
                    {
                        return;
                    }
                    if (outcome == ColituCoreRestartOutcome.Failed)
                    {
                        // The usual recovery: kill switch, three attempts, and the user is told.
                        LogConnection("ColituGecko: the restart did not bring it back; connecting again");
                        await OnTunnelLostAsync();
                        return;
                    }
                    await PauseAsync(TimeSpan.FromSeconds(2));
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.OnGeckoExited", ex);
            }
        });
    }

    /// <summary>Right after "Connected": a gecko-client that exited while the connect was finishing.</summary>
    private void CheckGeckoStillRunning()
    {
        if (_geckoRun != null && !ColituGecko.Instance.Running)
        {
            OnGeckoExited("gecko-client exited");
        }
    }

    /// <summary>
    /// gecko-client asked for a new configuration: fetched from the panel (the app's normal HTTP
    /// client) at most once per <see cref="ColituGeckoRules.ConfigRefreshInterval"/> and handed over.
    /// </summary>
    private void OnGeckoFloorChanged(long? issued, IReadOnlyDictionary<string, long>? revs)
    {
        lock (_sessionGate)
        {
            var current = _session.Preferences;
            var next = ColituGeckoRules.MergeFloor(new ColituGeckoFloor(current.GeckoMinIssued, current.GeckoSkinRevs), issued, revs);
            if (next.MinIssued == current.GeckoMinIssued && FloorEquals(next.SkinFloor, current.GeckoSkinRevs))
            {
                return;
            }
            // Kept in the app's own state: a lower value than the stored one is not taken (F-14, F-15).
            _session = _session with
            {
                Preferences = current with { GeckoMinIssued = next.MinIssued, GeckoSkinRevs = next.SkinFloor?.ToDictionary(r => r.Key, r => r.Value) }
            };
        }
        SaveState();
    }

    private static bool FloorEquals(IReadOnlyDictionary<string, long>? a, IReadOnlyDictionary<string, long>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a == null || a.All(r => b != null && b.TryGetValue(r.Key, out var v) && v == r.Value));

    private void OnGeckoNeedConfig(string reason)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _geckoRefreshedAt);
        if (last != 0 && now - last < (long)ColituGeckoRules.ConfigRefreshInterval.TotalMilliseconds)
        {
            return;
        }
        if (Interlocked.Exchange(ref _geckoRefreshing, 1) != 0)
        {
            return;
        }
        Interlocked.Exchange(ref _geckoRefreshedAt, now);
        _ = Task.Run(async () =>
        {
            try
            {
                LogConnection($"ColituGecko: new configuration requested ({reason})");
                var result = await LoadGeckoConfigAsync(CancellationToken.None, running: true);
                if (result.Signed is { } signedConfig)
                {
                    LogConnection(ColituGecko.Instance.SendConfig(signedConfig)
                        ? "ColituGecko: new configuration handed over"
                        : "ColituGecko: gecko-client did not take the new configuration");
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"ColituVpnService.OnGeckoNeedConfig: {ex.GetType().Name}");
            }
            finally
            {
                Interlocked.Exchange(ref _geckoRefreshing, 0);
            }
        });
    }
}
