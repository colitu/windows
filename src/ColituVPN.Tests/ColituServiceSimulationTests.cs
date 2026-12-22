using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using ServiceLib.Handler;
using ServiceLib.Manager;
using ServiceLib.Models;
using v2rayN.Services;
using Xunit;

namespace v2rayN.Tests;

/// <summary>
/// The service's own connect, disconnect, restart, reconnect and kill-switch code over a simulated
/// computer: core, network, Windows proxy, WFP filters and panel are replaced, nothing real is started or changed.
/// Waits of the reconnect loops run 200 times faster.
/// </summary>
internal sealed class SimulatedVpnService : ColituVpnService
{
    private int _failReloads;
    public volatile bool Internet = true;
    public volatile bool AdBlockAnswers = true;
    public volatile bool CoreUp;
    public volatile bool Filters;
    public volatile bool ProxyFails;
    public volatile bool ProxyOn;
    public volatile bool Ended;
    public int Starts;
    public int StopMs = 5;
    public int StartMs = 5;
    /// <summary>Awaited inside the next stop of the core (null: none).</summary>
    public Func<Task>? DuringStop;
    public Func<string?, Task<ColituGeckoConfigResult>> Panel = _ => Task.FromResult(Offered());
    public readonly ConcurrentQueue<string> Notices = new();
    /// <summary>Moments the kill switch was on but let traffic out: "connected" without filters, or a core stopped for a restart without them.</summary>
    public readonly ConcurrentQueue<string> Leaks = new();

    public SimulatedVpnService() : base(live: false)
    {
        Notice += Notices.Enqueue;
        StatusChanged += status =>
        {
            if (Preferences.KillSwitchEnabled && !Filters && status is ColituVpnStatus.Connected) Leaks.Enqueue("connected without filters");
        };
    }

    public static ColituGeckoConfigResult Offered(string? key = null) =>
        new(ColituGeckoOffer.Offered, new ColituGeckoSignedConfig(Encoding.UTF8.GetBytes("{}"), "1:00", key));

    /// <summary>The next <paramref name="count"/> starts of the core fail.</summary>
    public void FailStarts(int count) => Volatile.Write(ref _failReloads, count);

    public override bool KillSwitchEngaged => Filters;
    private protected override bool CoreAlive => CoreUp;
    private protected override Task EnsureCoreReadyAsync() => Task.CompletedTask;
    private protected override void EnsureAdministratorForVpn() { }
    private protected override Task RefreshAppPinsAsync(CancellationToken token) => Task.CompletedTask;
    private protected override Task ApplyRuntimePreferencesAsync(ColituVpnPreferences preferences) => Task.CompletedTask;
    private protected override Task<bool> AdBlockDnsAnswersAsync(int port, NetworkCredential? credentials) => Task.FromResult(AdBlockAnswers);
    private protected override Task<ColituPathState> DiagnosePathAsync() => Task.FromResult(Internet ? ColituPathState.Reachable : ColituPathState.Offline);
    private protected override Task PauseAsync(TimeSpan time) => Task.Delay(time / 200);
    private protected override Task<ColituGeckoConfigResult> AskGeckoConfigAsync(string? deviceKey, CancellationToken token) => Panel(deviceKey);

    private protected override Task<bool> SetSystemProxyAsync(bool off)
    {
        if (ProxyFails) throw new IOException("registry");
        ProxyOn = !off;
        return Task.FromResult(true);
    }

    private protected override async Task StopCoreAsync()
    {
        if (Interlocked.Exchange(ref DuringStop, null) is { } during) await during();
        await Task.Delay(StopMs);
        CoreUp = false;
    }

    private protected override async Task ReloadCoreAsync(CancellationToken token = default)
    {
        Interlocked.Increment(ref Starts);
        await Task.Delay(StartMs, token);
        if (Interlocked.Decrement(ref _failReloads) >= 0) throw new InvalidOperationException("VPN core failed to start");
        CoreUp = true;
    }

    private protected override async Task<ColituTrafficProbeResult> VerifyConnectionActiveAsync(ColituVpnServer? server, int rounds = 2,
        CancellationToken token = default, TimeSpan? roundTimeout = null, bool primaryOnly = false)
    {
        await Task.Delay(2, token);
        return new ColituTrafficProbeResult(CoreUp && Internet, "simulated");
    }

    private protected override async Task<bool> TryGeckoStepAsync(bool manual, string why, CancellationToken token)
    {
        UseGeckoOnly();
        await StopCoreAsync();
        await ReloadCoreAsync(token);
        if (!(await VerifyConnectionActiveAsync(null, 1, token)).Success) throw new ColituConnectException("no traffic");
        return true;
    }

    /// <summary>Holds the watchdog's traffic check until it completes (null: none).</summary>
    public Task? HoldWatchdog;
    public volatile bool Watching;
    public volatile bool ConnectionsDied;

    public Task<bool> ArmAsync() => EngageKillSwitchAsync("late recovery");

    public Task ResumeAsync() => CheckAfterResumeAsync(System.Diagnostics.Stopwatch.StartNew());

    /// <summary>Holds the answer of the check after sleep (null: none).</summary>
    public Task? HoldResumeProbe;

    private protected override async Task<ColituTrafficProbeResult> ProbeAfterResumeAsync()
    {
        var died = ConnectionsDied;
        if (HoldResumeProbe is { } hold) await hold;
        return new ColituTrafficProbeResult(!died, "simulated");
    }

    private protected override async Task WatchTrafficAsync(long now)
    {
        if (HoldWatchdog is { } hold)
        {
            Watching = true;
            await hold;
            return;
        }
        if (Internet) await OnWatchHealthyAsync(now);
        else await RecoverTunnelAsync("tunnel carries no traffic");
    }

    private protected override async Task<bool> ArmFiltersAsync(string reason)
    {
        await Task.Yield();
        Filters = true;
        return true;
    }

    private protected override async Task DisarmFiltersAsync(string reason)
    {
        await Task.Yield();
        Filters = false;
    }

    public void KillCore() { CoreUp = false; OnCoreExited(); }

    public void KillGecko() => OnGeckoExited("gecko-client exited");
}

[Collection("ColituGecko sidecar")]
public sealed class ColituServiceSimulationTests : IDisposable
{
    private static readonly FieldInfo ConfigField = typeof(AppManager).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private readonly object? _config = ConfigField.GetValue(AppManager.Instance);
    private readonly CancellationTokenSource _ticking = new();
    /// <summary>COLITU_SIM_SEEDS: more for a long run.</summary>
    private static readonly int Seeds = int.TryParse(Environment.GetEnvironmentVariable("COLITU_SIM_SEEDS"), out var seeds) ? seeds : 20;
    private static readonly int FirstSeed = int.TryParse(Environment.GetEnvironmentVariable("COLITU_SIM_FIRST"), out var first) ? first : 1;
    private static readonly ColituVpnServer Server = new() { Id = "sim-1", Host = "192.0.2.1" };

    public ColituServiceSimulationTests()
    {
        ConfigField.SetValue(AppManager.Instance, new Config
        {
            CoreBasicItem = new(), TunModeItem = new(), SystemProxyItem = new(), GuiItem = new(), SimpleDNSItem = new(), Inbound = []
        });
        ColituAdBlock.Health.Reset();
    }

    public void Dispose()
    {
        _ticking.Cancel();
        ColituAdBlock.ResetForTest(null);
        ColituAdBlock.Health.Reset();
        ConfigField.SetValue(AppManager.Instance, _config);
    }

    private async Task<SimulatedVpnService> ConnectedAsync(bool killSwitch = true, bool adBlock = false, bool connect = true)
    {
        var vpn = new SimulatedVpnService();
        vpn.SelectServer(Server);
        await vpn.LoadGeckoConfigAsync(CancellationToken.None);
        await vpn.UpdatePreferencesAsync(vpn.Preferences with
        {
            KillSwitchEnabled = killSwitch, AdBlockEnabled = adBlock, ConnectionMode = ColituConnectionModes.Proxy
        });
        vpn.SetPreferredTransport(ColituGeckoRules.Protocol);
        vpn.GeckoPicked.Should().BeTrue();
        if (connect)
        {
            await vpn.ConnectAsync(Server);
            vpn.Status.Should().Be(ColituVpnStatus.Connected);
        }
        _ = Task.Run(async () =>
        {
            while (!_ticking.IsCancellationRequested && !vpn.Ended)
            {
                await vpn.WatchdogTickAsync();
                await Task.Delay(5);
            }
        });
        return vpn;
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int ms = 4000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < ms)
        {
            if (condition()) return true;
            await Task.Delay(5);
        }
        return condition();
    }

    [Fact]
    public async Task CoreDies_IsConnectedAgain()
    {
        var vpn = await ConnectedAsync();
        vpn.KillCore();
        (await UntilAsync(() => vpn is { CoreUp: true, Status: ColituVpnStatus.Connected })).Should().BeTrue($"status {vpn.Status}");
        vpn.Filters.Should().BeTrue();
    }

    [Fact]
    public async Task AdBlockPauses_AndTheRestartFails_IsNotStuckReconnecting()
    {
        ColituAdBlock.ResetForTest(["https://dns.example/dns-query"]);
        var vpn = await ConnectedAsync(adBlock: true);
        vpn.FailStarts(1);
        vpn.AdBlockAnswers = false;
        // Two silent checks already; the watchdog's next one pauses ad blocking.
        ColituAdBlock.Health.Record(false, long.MinValue / 4);
        ColituAdBlock.Health.Record(false, long.MinValue / 4);
        (await UntilAsync(() => ColituAdBlock.Health.Paused)).Should().BeTrue();
        (await UntilAsync(() => vpn is { CoreUp: true, Status: ColituVpnStatus.Connected })).Should().BeTrue($"status {vpn.Status}, core up {vpn.CoreUp}");
    }

    [Fact]
    public async Task GeckoClientDies_AndTheFirstReconnectFails_KeepsTryingAndTellsTheUser()
    {
        var vpn = await ConnectedAsync();
        // The restart and the first reconnect fail; the second would work.
        vpn.FailStarts(2);
        vpn.KillGecko();
        (await UntilAsync(() => vpn is { CoreUp: true, Status: ColituVpnStatus.Connected } && vpn.Starts >= 4)).Should().BeTrue($"status {vpn.Status}, starts {vpn.Starts}");
        (await UntilAsync(() => vpn.Notices.Contains("info.reconnected"))).Should().BeTrue();
    }

    [Fact]
    public async Task DisconnectWhileAReconnectStopsTheCore_EndsTheReconnect()
    {
        var vpn = await ConnectedAsync();
        var starts = vpn.Starts;
        Task? disconnect = null;
        vpn.DuringStop = () =>
        {
            disconnect = vpn.DisconnectAsync();
            return Task.CompletedTask;
        };
        await vpn.ReconnectAsync();
        await disconnect!;
        vpn.Status.Should().Be(ColituVpnStatus.Disconnected);
        (vpn.CoreUp, vpn.Filters).Should().Be((false, false));
        vpn.Starts.Should().Be(starts, "the user disconnected before the core was started again");
    }

    [Fact]
    public async Task DisconnectWhileAConnectWaits_Wins()
    {
        var vpn = await ConnectedAsync(connect: false);
        vpn.StartMs = 60;
        var first = vpn.ConnectAsync(Server);
        var second = vpn.ConnectAsync(Server);
        await vpn.DisconnectAsync();
        await Task.WhenAll(first, second);
        await Task.Delay(50);
        vpn.Status.Should().Be(ColituVpnStatus.Disconnected);
        (vpn.CoreUp, vpn.Filters).Should().Be((false, false));
        vpn.Starts.Should().BeLessThanOrEqualTo(1, "the connect that waited was already unwanted");
    }

    [Fact]
    public async Task DisconnectOpensTheInternet_EvenWhenTheProxyCannotBeRestored()
    {
        var vpn = await ConnectedAsync();
        vpn.ProxyFails = true;
        try { await vpn.DisconnectAsync(); } catch (IOException) { }
        vpn.Filters.Should().BeFalse("nothing opens it again after a disconnect");
        vpn.Status.Should().Be(ColituVpnStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectThatWaitedForADisconnect_DoesNotBringTheTunnelBack()
    {
        var vpn = await ConnectedAsync();
        vpn.StopMs = 40;
        var disconnect = vpn.DisconnectAsync();
        var reconnect = vpn.ReconnectAsync();
        await Task.WhenAll(disconnect, reconnect);
        vpn.Status.Should().Be(ColituVpnStatus.Disconnected);
        (vpn.CoreUp, vpn.Filters).Should().Be((false, false));
    }

    [Fact]
    public async Task ARecoveryThatArmsLate_DoesNotCloseTheInternetAfterADisconnect()
    {
        var vpn = await ConnectedAsync();
        await vpn.DisconnectAsync();
        (await vpn.ArmAsync()).Should().BeFalse();
        vpn.Filters.Should().BeFalse();
        await vpn.ConnectAsync(Server);
        (vpn.Status, vpn.Filters).Should().Be((ColituVpnStatus.Connected, true), "the next connect arms as usual");
    }

    [Fact]
    public async Task WakingUpWhileTheWatchdogIsBusy_StillChecksTheTunnel()
    {
        var vpn = await ConnectedAsync();
        var hold = new TaskCompletionSource();
        vpn.HoldWatchdog = hold.Task;
        (await UntilAsync(() => vpn.Watching)).Should().BeTrue();
        vpn.ConnectionsDied = true;
        var starts = vpn.Starts;
        var resume = vpn.ResumeAsync();
        await Task.Delay(50);
        // The watchdog's own check started before the sleep: it saw nothing wrong.
        hold.SetResult();
        await resume.WaitAsync(TimeSpan.FromSeconds(5));
        (await UntilAsync(() => vpn.Starts > starts && vpn is { Status: ColituVpnStatus.Connected, CoreUp: true })).Should().BeTrue($"status {vpn.Status}, starts {vpn.Starts}");
    }

    [Fact]
    public async Task SwitchingToAServerThatIsOff_IsAnError_NotReconnectingForEver()
    {
        var vpn = await ConnectedAsync();
        var switching = () => vpn.SwitchServerAsync(new ColituVpnServer { Id = "sim-off", Host = "192.0.2.2", Available = false });
        await switching.Should().ThrowAsync<ColituConnectException>();
        (vpn.Status, vpn.CoreUp, vpn.ProxyOn).Should().Be((ColituVpnStatus.Error, false, false));
        vpn.KillSwitchHeldAfterFailure.Should().BeTrue("fail-closed, and the user sees why");
        await vpn.ConnectAsync(Server);
        (vpn.Status, vpn.Filters).Should().Be((ColituVpnStatus.Connected, true));
    }

    [Fact]
    public async Task ALateAnswerAboutTheOldTunnel_DoesNotRebuildTheNewOne()
    {
        var vpn = await ConnectedAsync();
        var hold = new TaskCompletionSource();
        vpn.HoldResumeProbe = hold.Task;
        vpn.ConnectionsDied = true;
        var resume = vpn.ResumeAsync();
        await Task.Delay(50);
        await vpn.ReconnectAsync();
        vpn.ConnectionsDied = false;
        var starts = vpn.Starts;
        hold.SetResult();
        await resume.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        (vpn.Starts, vpn.Status).Should().Be((starts, ColituVpnStatus.Connected));
    }

    [Fact]
    public async Task ArmingAfterTheKillSwitchWasTurnedOff_ChangesNothing()
    {
        var vpn = await ConnectedAsync();
        await vpn.UpdatePreferencesAsync(vpn.Preferences with { KillSwitchEnabled = false });
        (await UntilAsync(() => !vpn.Filters)).Should().BeTrue();
        (await vpn.ArmAsync()).Should().BeFalse();
        vpn.Filters.Should().BeFalse();
    }

    /// <summary>Random orders of everything that can happen; whatever the order, the end state is the one the user asked for.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RandomEvents_EndInTheStateTheUserAskedFor(bool killSwitch)
    {
        (long Ms, string What) slowest = default;
        // Each seed is a computer of its own; four at a time (more only queue behind Windows' network queries).
        await Parallel.ForEachAsync(Enumerable.Range(FirstSeed, Seeds), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (seed, _) =>
        {
            var random = new Random(seed);
            var vpn = await ConnectedAsync(killSwitch);
            var wanted = true;
            var trace = new List<string>();
            var tasks = new List<Task>();
            for (var step = 0; step < 14; step++)
            {
                var action = random.Next(8);
                trace.Add(action.ToString());
                switch (action)
                {
                    case 0: vpn.KillCore(); break;
                    case 1: vpn.FailStarts(random.Next(1, 4)); vpn.KillCore(); break;
                    case 2: wanted = false; tasks.Add(vpn.DisconnectAsync()); break;
                    case 3: wanted = true; tasks.Add(Quiet(vpn.ConnectAsync(Server))); break;
                    case 4 when wanted: tasks.Add(Quiet(vpn.SwitchServerAsync(Server))); break;
                    case 5 when vpn.Status == ColituVpnStatus.Connected: tasks.Add(Quiet(vpn.ReconnectAsync())); break;
                    case 6: vpn.Internet = false; break;
                    case 7: vpn.Internet = true; break;
                }
                await Task.Delay(random.Next(0, 12));
            }
            vpn.Internet = true;
            vpn.FailStarts(0);
            var because = $"seed {seed}, events {string.Join(",", trace)}, wanted {wanted}";
            var all = Task.WhenAll(tasks);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(60))) != all)
            {
                Assert.Fail($"{because}: never finished: {string.Join(" ", tasks.Select((task, i) => $"{i}:{task.Status}"))}; {State(vpn)}, starts {vpn.Starts}, log: {string.Join(" | ", vpn.Notices.TakeLast(5))}");
            }
            await all;
            if (watch.ElapsedMilliseconds > slowest.Ms) slowest = (watch.ElapsedMilliseconds, because);
            if (!wanted)
            {
                (await UntilAsync(() => vpn is { Status: ColituVpnStatus.Disconnected, CoreUp: false, Filters: false })).Should().BeTrue($"{because}: {State(vpn)}");
                await Task.Delay(120);
                vpn.Status.Should().Be(ColituVpnStatus.Disconnected, because);
                (vpn.CoreUp, vpn.Filters).Should().Be((false, false), because);
            }
            else
            {
                // Connected, or an error the user sees; never an endless "Connecting" and never "Connected" without a core.
                (await UntilAsync(() => vpn is { Status: ColituVpnStatus.Connected, CoreUp: true } || (!killSwitch && vpn.Status == ColituVpnStatus.Error)
                    || (vpn.Status == ColituVpnStatus.Error && vpn.KillSwitchHeldAfterFailure))).Should().BeTrue($"{because}: {State(vpn)}");
            }
            vpn.Ended = true;
            vpn.Leaks.Should().BeEmpty(because);
        });
        TestContext.Current.TestOutputHelper?.WriteLine($"slowest: {slowest.Ms} ms, {slowest.What}");

        static async Task Quiet(Task task)
        {
            try { await task; }
            catch (Exception ex) when (ex is ColituConnectException or OperationCanceledException) { }
        }

        static string State(SimulatedVpnService vpn) => $"status {vpn.Status}, core {vpn.CoreUp}, filters {vpn.Filters}";
    }

    [Fact]
    public async Task NextAccount_NeverGetsThePreviousAccountsGeckoConfiguration()
    {
        var vpn = await ConnectedAsync(connect: false);
        vpn.GeckoOffer.Should().Be(ColituGeckoOffer.Offered);
        // An answer still on its way when the user signs out.
        var answer = new TaskCompletionSource<ColituGeckoConfigResult>();
        vpn.Panel = _ => answer.Task;
        var late = vpn.LoadGeckoConfigAsync(CancellationToken.None);
        ColituGeckoStore.Instance.ForgetAccount();
        vpn.OnGeckoAccountForgotten();
        answer.SetResult(SimulatedVpnService.Offered());
        (await late).Signed.Should().BeNull();
        vpn.GeckoOffer.Should().Be(ColituGeckoOffer.Unknown);
        // The next account's first question gets no answer: nothing of the old one may stand in.
        vpn.Panel = _ => throw new HttpRequestException("offline");
        await vpn.LoadGeckoConfigAsync(CancellationToken.None);
        vpn.GeckoOffer.Should().NotBe(ColituGeckoOffer.Offered);
    }
}
