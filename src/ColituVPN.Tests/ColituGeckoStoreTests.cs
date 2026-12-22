using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using v2rayN.Services;
using Xunit;

namespace v2rayN.Tests;

/// <summary>Gecko protocol version 1: the device key, the network memory and what gecko-client gets of them.</summary>
[Collection("ColituGecko sidecar")]
public sealed class ColituGeckoStoreTests : IDisposable
{
    private static readonly string Seed = new('a', 64);
    private static readonly string Public = "01" + new string('b', 64);
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"colitu-gecko-{Guid.NewGuid():N}.bin");

    public void Dispose() => File.Delete(_file);

    private ColituGeckoStore Store() => new(() => _file);

    private static ColituGeckoDeviceKey Key(char seed = 'a', char pub = 'b') => new(new string(seed, 64), "01" + new string(pub, 64));

    [Fact]
    public void Key_IsMadeOnce_KeptAcrossRuns_AndEncryptedOnDisk()
    {
        var made = 0;
        var key = Store().DeviceKeyOr(() => { made++; return Key(); });
        key!.Public.Should().Be(Public);
        Store().DeviceKeyOr(() => { made++; return Key('c', 'd'); }).Should().Be(key);
        made.Should().Be(1);
        var raw = Encoding.Latin1.GetString(File.ReadAllBytes(_file));
        raw.Should().NotContain(Seed).And.NotContain(Public);
        key.ToString().Should().NotContain(Seed);
    }

    [Fact]
    public void SigningOut_DropsTheKey_KeepsTheMemory_AndRefusesAKeyMadeForTheOldAccount()
    {
        var store = Store();
        store.DeviceKeyOr(() => Key());
        store.Memory = """{"nets":{}}""";
        var told = 0;
        store.AccountForgotten += () => told++;
        store.ForgetAccount();
        (store.DeviceKey, store.Account, told).Should().Be((null, 1, 1));
        Store().DeviceKey.Should().BeNull("not on disk either");
        Store().Memory.Should().Be("""{"nets":{}}""");
        store.DeviceKeyOr(() => { store.ForgetAccount(); return Key(); }).Should().BeNull();
        store.DeviceKey.Should().BeNull();
    }

    [Fact]
    public void ADamagedFile_OrAKeyThatCannotBeMade_MeansNoKey_NotACrash()
    {
        File.WriteAllText(_file, "not DPAPI");
        Store().DeviceKey.Should().BeNull();
        Store().DeviceKeyOr(() => null).Should().BeNull();
        ColituGeckoStore.MakeKey(_file + ".missing").Should().BeNull();
        new ColituGeckoStore(() => Path.Combine(_file, "no", "folder")).DeviceKeyOr(() => Key()).Should().BeNull("a key that is not kept would bind tickets to nothing");
    }

    [Fact]
    public void Memory_HasALimit()
    {
        var store = Store();
        store.Memory = "{}";
        store.Memory = new string('x', ColituGeckoRules.MaxMemoryChars + 1);
        store.Memory.Should().Be("{}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"seed\":1,\"public\":2}")]
    [InlineData("{\"seed\":\"aa\",\"public\":\"01bb\"}")]
    [InlineData("usage: gecko-client")]
    public void AnythingButAKeyLine_IsNoKey(string line) => ColituGeckoDeviceKey.Parse(line).Should().BeNull();

    [Fact]
    public void FirstLine_CarriesKeyNetworkAndMemory_AndLeavesThemOutWhenMissing()
    {
        var config = new ColituGeckoSignedConfig("{}"u8.ToArray(), "1:00", Public);
        var launch = new ColituGeckoLaunch(1, "u", "p");
        var full = ColituGeckoRules.Secrets(launch, config, null, Key(), "wifi|AS1", """{"a":[1,2]}""");
        full.TrimEnd('\n').Should().NotContain("\n");
        var line = JsonNode.Parse(full)!.AsObject();
        ((string?)line["device_key"]).Should().Be(Seed);
        ((string?)line["network"]).Should().Be("wifi|AS1");
        line["memory"]!["a"]!.AsArray().Count.Should().Be(2);
        var bare = JsonNode.Parse(ColituGeckoRules.Secrets(launch, config, null, null, "", "[1]"))!.AsObject();
        new[] { "device_key", "network", "memory" }.Should().OnlyContain(name => !bare.ContainsKey(name));
    }

    [Fact]
    public void MemoryEvent_IsParsed_AndNeverDescribedWithItsContent()
    {
        var evt = ColituGeckoRules.ParseEvent("""gecko-client: event {"event":"memory","memory":{"n":{"secret-net":1}}}""")
            ?? ColituGeckoRules.ParseEvent("""gecko-client: event {"kind":"memory","memory":{"n":{"secret-net":1}}}""");
        evt!.Memory.Should().Contain("secret-net");
        evt.Describe().Should().NotContain("secret-net");
    }
}
