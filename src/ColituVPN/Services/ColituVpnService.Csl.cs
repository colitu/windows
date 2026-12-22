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
    // ── CSL alpha (ColituCsl) ──────────────────────────────────────────────
    /// <summary>
    /// CSL for the core about to start, or null. The spare carrier only when the warm spare runs on
    /// the same server: another node's CSL port does not know this session.
    /// </summary>
    private ColituCslPlan? PlanCsl(ProfileItem profile)
    {
        var preferenceOn = Preferences.CslAlphaEnabled;
        // A ColituGecko connection has no server, so no CSL either.
        var reason = _geckoPlan != null && preferenceOn
            ? "ColituGecko connection"
            : ColituCslRules.OffReason(preferenceOn, _cslConfig, _cslMultihop, File.Exists(ColituCsl.ExecutablePath), _cslFailure);
        if (reason != null)
        {
            // Only those who turned it on hear about it.
            if (preferenceOn)
            {
                LogConnection($"CSL alpha: off ({reason})");
            }
            return null;
        }
        var spare = _sparePlan is { NextServerId: null } plan && string.Equals(plan.PrimaryIndexId, profile.IndexId, StringComparison.Ordinal) ? plan : null;
        // csl-client's own SOCKS port gets a per-run account too: only the core may use it.
        var socks = ColituWarmSpare.NewVerifyInbound();
        return new ColituCslPlan(profile.IndexId, socks.Port, _cslConfig!.Port,
            ColituWarmSpare.NewVerifyInbound(), ColituCslRules.FamilyOf(profile.ConfigType),
            spare != null ? ColituWarmSpare.NewVerifyInbound() : null, spare != null ? ColituCslRules.FamilyOf(spare.Spare.ConfigType) : null,
            socks.User, socks.Password);
    }

    /// <summary>The CSL stage of <see cref="PostProcessConfig"/>: the main core's config only; without a plan the config is returned as it is.</summary>
    private string ApplyCsl(CoreConfigContext context, string json)
    {
        var plan = _cslPlan;
        if (plan == null || !string.Equals(context.Node?.IndexId, plan.PrimaryIndexId, StringComparison.Ordinal))
        {
            return json;
        }
        try
        {
            if (ColituCslRules.Apply(json, context.RunCoreType == ECoreType.sing_box, plan) is { } applied)
            {
                _cslApplied = applied;
                return applied.Config;
            }
            _cslFailure = $"the {context.RunCoreType} config could not take CSL";
            LogConnection($"CSL alpha: off ({_cslFailure})");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyCsl", ex);
        }
        return json;
    }

    /// <summary>Starts csl-client for a core whose config got CSL; false when it could not start (the caller reloads without CSL).</summary>
    private bool StartCsl()
    {
        if (_cslApplied is not { } applied || _cslPlan is not { } plan || _cslConfig?.Credential is not { } credential)
        {
            return true;
        }
        try
        {
            var launch = new ColituCslLaunch(plan.SocksPort, plan.ServerPort, ColituCslRules.Carriers(plan, applied.SpareAttached), plan.SocksUser, plan.SocksPassword);
            _cslRun = ColituCsl.Instance.Start(launch, credential, LogConnection);
            return true;
        }
        catch (Exception ex)
        {
            ColituCsl.Instance.Stop();
            _cslRun = null;
            _cslFailure = $"csl-client could not start ({ex.GetType().Name})";
            LogConnection($"CSL alpha: off ({_cslFailure})");
            return false;
        }
    }

    /// <summary>
    /// After the connect check passed (it runs through the check inbounds, outside CSL): csl-client
    /// has a carrier within 10 s of its start, or the core is reloaded without CSL.
    /// </summary>
    private async Task SettleCslAsync(ColituVpnServer? server, CancellationToken token)
    {
        if (_cslRun is not { } run)
        {
            return;
        }
        var verdict = await run.Ready.WaitAsync(token);
        if (verdict.Length == 0)
        {
            LogConnection($"CSL alpha: on (carriers {run.Launch.Describe()})");
            return;
        }
        _cslFailure = verdict;
        _cslRun = null;
        LogConnection($"CSL alpha: off ({verdict}); reloading the core without CSL");
        ColituCsl.Instance.Stop();
        await ReloadCoreAsync(token);
        var probe = await VerifyConnectionActiveAsync(server, 1, token, TimeSpan.FromSeconds(5));
        LogConnection($"Core without CSL: traffic check {(probe.Success ? "passed" : "failed (the watcher takes over)")}");
    }

    /// <summary>csl-client was on and exited: TCP has nowhere to go, so the core is restarted without CSL.</summary>
    private protected void OnCslExited(string reason)
    {
        if (Status != ColituVpnStatus.Connected || _userDisconnected)
        {
            // A connect or restart in progress settles CSL itself (and checks it once connected).
            return;
        }
        _cslFailure = reason;
        _cslRun = null;
        LogConnection($"CSL alpha: off ({reason}); restarting the core without CSL");
        _ = Task.Run(async () =>
        {
            try
            {
                // Another restart may hold the connection lock (it is skipped then): try a few times
                // until the running config has no CSL.
                for (var attempt = 0; attempt < 5 && _cslApplied != null && Status == ColituVpnStatus.Connected && !_userDisconnected; attempt++)
                {
                    if (!await TryRestartCoreAsync("CSL alpha off", quick: true))
                    {
                        await OnTunnelLostAsync();
                        return;
                    }
                    if (_cslApplied != null)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2));
                    }
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.OnCslExited", ex);
            }
        });
    }

    /// <summary>Right after "Connected": a csl-client that exited while the connect was finishing.</summary>
    private void CheckCslStillRunning()
    {
        if (_cslRun != null && !ColituCsl.Instance.Running)
        {
            OnCslExited("csl-client exited");
        }
    }
}
