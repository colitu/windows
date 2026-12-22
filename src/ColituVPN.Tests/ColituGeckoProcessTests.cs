using System.Diagnostics;
using System.IO;
using AwesomeAssertions;
using v2rayN.Services;
using Xunit;

namespace v2rayN.Tests;

/// <summary>
/// <see cref="ColituGecko"/> with a gecko-client that misbehaves (TestData/fake-gecko-client, COLITU_FAKE_GECKO names the
/// built program), and the key a real one makes (COLITU_GECKO_LAB_CLIENT). Skipped without them.
/// </summary>
[Collection("ColituGecko sidecar")]
public sealed class ColituGeckoProcessTests : IDisposable
{
    private readonly List<string> _log = [];
    private readonly List<string> _exits = [];

    public ColituGeckoProcessTests() => ColituGecko.Instance.Exited += _exits.Add;

    public void Dispose()
    {
        ColituGecko.Instance.Exited -= _exits.Add;
        ColituGecko.Instance.Stop();
        ColituGecko.PathOverride = null;
        ColituGecko.StdinWait = TimeSpan.FromSeconds(5);
        Environment.SetEnvironmentVariable("FAKE_GECKO_MODE", null);
    }

    private static string Fake()
    {
        var fake = Environment.GetEnvironmentVariable("COLITU_FAKE_GECKO");
        Assert.SkipWhen(string.IsNullOrEmpty(fake), "COLITU_FAKE_GECKO is not set");
        return fake!;
    }

    private ColituGeckoRun Start(string mode, string? key = null)
    {
        ColituGecko.PathOverride = Fake();
        Environment.SetEnvironmentVariable("FAKE_GECKO_MODE", mode);
        // Longer than a pipe's buffer, as a real configuration is.
        var config = new ColituGeckoSignedConfig(new byte[200_000], "1:00", key);
        return ColituGecko.Instance.Start(new ColituGeckoLaunch(1, "user", "password-in-log"), config, null, line => { lock (_log) _log.Add(line); },
            key == null ? null : new ColituGeckoDeviceKey(new string('a', 64), key), "net");
    }

    private static Task<string> VerdictAsync(ColituGeckoRun run) => run.Ready.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    [Fact]
    public async Task WhatItWritesWhileStopping_IsKept()
    {
        ColituGeckoStore.Instance.Memory = null;
        IReadOnlyDictionary<string, long>? revs = null;
        void OnFloor(long? issued, IReadOnlyDictionary<string, long>? held) => revs = held;
        ColituGecko.Instance.FloorChanged += OnFloor;
        try
        {
            (await VerdictAsync(Start("normal"))).Should().Be("");
            ColituGecko.Instance.Stop();
            ColituGeckoStore.Instance.Memory.Should().Contain("written at stop");
            revs.Should().ContainKey("prod-tls").WhoseValue.Should().Be(7);
            _exits.Should().BeEmpty();
        }
        finally
        {
            ColituGecko.Instance.FloorChanged -= OnFloor;
            ColituGeckoStore.Instance.Memory = null;
        }
    }

    [Fact]
    public void OneThatNeverReads_DoesNotHoldTheConnect()
    {
        Fake();
        ColituGecko.StdinWait = TimeSpan.FromMilliseconds(500);
        var watch = Stopwatch.StartNew();
        var start = () => Start("deaf");
        start.Should().Throw<TimeoutException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        ColituGecko.Instance.Running.Should().BeFalse();
    }

    [Fact]
    public async Task OneThatHangsAtStop_IsEnded()
    {
        var run = Start("hangs-at-stop");
        await VerdictAsync(run);
        var watch = Stopwatch.StartNew();
        ColituGecko.Instance.Stop();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
        var alive = () => Process.GetProcessById(run.ProcessId).HasExited;
        alive.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task DyingBeforeItsSession_IsAVerdict_AndLater_AnExit()
    {
        (await VerdictAsync(Start("dies-first"))).Should().NotBeEmpty();
        _exits.Should().BeEmpty();
        (await VerdictAsync(Start("dies-later"))).Should().Be("");
        for (var i = 0; i < 100 && _exits.Count == 0; i++) await Task.Delay(30, TestContext.Current.CancellationToken);
        _exits.Should().HaveCount(1);
    }

    [Fact]
    public async Task Garbage_ChangesNothing_AndNoSecretIsLogged()
    {
        (await VerdictAsync(Start("garbage"))).Should().Be("");
        ColituGecko.Instance.Stop();
        lock (_log) _log.Should().NotContain(line => line.Contains("password-in-log"));
    }

    [Fact]
    public async Task AConfigurationForAnotherKey_IsNotHandedOver()
    {
        var key = "01" + new string('b', 64);
        await VerdictAsync(Start("normal", key));
        ColituGecko.Instance.DeviceKey.Should().Be(key);
        ColituGecko.Instance.SendConfig(new ColituGeckoSignedConfig("{}"u8.ToArray(), "1:00")).Should().BeFalse();
        ColituGecko.Instance.SendConfig(new ColituGeckoSignedConfig("{}"u8.ToArray(), "1:00", key)).Should().BeTrue();
    }

    [Fact]
    public void TheRealGeckoClient_MakesAKey()
    {
        var client = Environment.GetEnvironmentVariable("COLITU_GECKO_LAB_CLIENT");
        Assert.SkipWhen(string.IsNullOrEmpty(client), "COLITU_GECKO_LAB_CLIENT is not set");
        var key = ColituGeckoStore.MakeKey(client!);
        key.Should().NotBeNull();
        ColituGeckoStore.MakeKey(client!).Should().NotBe(key);
    }
}
