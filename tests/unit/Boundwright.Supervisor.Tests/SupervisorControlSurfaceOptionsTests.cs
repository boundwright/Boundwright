using Microsoft.Extensions.Configuration;

namespace Boundwright.Supervisor.Tests;

/// <summary>
/// The assigned Supervisor reaches the Worker through one control surface and presents its per-run capability. A
/// missing URL or capability is a startup refusal, not a first call that could not succeed. SPEC §6.2, §17 SEC-06,
/// ADR-0045.
/// </summary>
public sealed class SupervisorControlSurfaceOptionsTests
{
    private static IConfiguration Configured(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    [Fact]
    public void TheSupervisorOwnSection_IsBound()
    {
        var options = SupervisorControlSurfaceOptions.Bind(Configured(
            ("Supervisor:ControlSurface:BaseUrl", "http://worker.platform:8081"),
            ("Supervisor:ControlSurface:Capability", "capability"),
            ("Supervisor:ControlSurface:PollInterval", "00:00:07")));

        Assert.Equal("http://worker.platform:8081", options.BaseUrl);
        Assert.Equal("capability", options.Capability);
        Assert.Equal(TimeSpan.FromSeconds(7), options.PollInterval);
    }

    [Fact]
    public void ACapabilityFile_IsReadAndTrimmed_AndWinsOverTheInlineValue()
    {
        var path = Path.Combine(Path.GetTempPath(), $"boundwright-capability-{Guid.NewGuid():N}");
        File.WriteAllText(path, "  from-the-file\n");

        try
        {
            var options = SupervisorControlSurfaceOptions.Bind(Configured(
                ("Supervisor:ControlSurface:BaseUrl", "http://worker.platform:8081"),
                ("Supervisor:ControlSurface:Capability", "from-the-configuration"),
                ("Supervisor:ControlSurface:CapabilityFile", path)));

            Assert.Equal("from-the-file", options.Capability);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AMissingBaseUrl_Throws()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => SupervisorControlSurfaceOptions.Bind(Configured(
            ("Supervisor:ControlSurface:Capability", "capability"))));

        Assert.Contains("BaseUrl", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARelativeBaseUrl_Throws()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => SupervisorControlSurfaceOptions.Bind(Configured(
            ("Supervisor:ControlSurface:BaseUrl", "/worker"),
            ("Supervisor:ControlSurface:Capability", "capability"))));

        Assert.Contains("absolute", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingCapability_Throws()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => SupervisorControlSurfaceOptions.Bind(Configured(
            ("Supervisor:ControlSurface:BaseUrl", "http://worker.platform:8081"))));

        Assert.Contains("Capability", exception.Message, StringComparison.Ordinal);
    }
}
