using System.Net.Sockets;
using System.Text;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Host.Health;
using Altivy.PocketRelay.Tests.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Health;

/// <summary>Estado de saúde (S7-01): registro, arquivo, <c>--health</c>, worker e aviso ao systemd.</summary>
[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class HealthTest : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pocketrelay-health-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void OverallIsTheWorstComponent()
    {
        var registry = new HealthRegistry(TimeProvider.System);
        HealthRegistry.Overall(registry.Snapshot()).ShouldBe(HealthState.Healthy);

        registry.Report("teams", HealthState.Degraded, "Workflow fora");
        registry.Report("database", HealthState.Healthy, "ok");
        HealthRegistry.Overall(registry.Snapshot()).ShouldBe(HealthState.Degraded);

        registry.Report("database", HealthState.Unhealthy, "travado");
        HealthRegistry.Overall(registry.Snapshot()).ShouldBe(HealthState.Unhealthy);

        registry.Remove("database");
        registry.Snapshot().Select(entry => entry.Name).ShouldBe(["teams"]);
    }

    [Fact]
    public void FileRoundTripsAndIsPrivate()
    {
        var path = Path.Combine(_folder.FullName, "state", "health.json");
        var report = Report(HealthState.Degraded);

        HealthFile.Write(path, report);
        var read = HealthFile.Read(path).ShouldNotBeNull();

        read.Version.ShouldBe("9.9.9");
        read.ProcessId.ShouldBe(4242);
        read.At.ShouldBe(s_now);
        read.Interval.ShouldBe(TimeSpan.FromSeconds(15));
        read.State.ShouldBe(HealthState.Degraded);
        read.Components.Select(entry => (entry.Name, entry.State, entry.Detail)).ShouldBe([("database", HealthState.Healthy, "ok"), ("teams", HealthState.Degraded, "Workflow fora")]);
        File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ não é json")]
    [InlineData("""{"schemaVersion":99,"at":"2026-12-07T12:00:00Z"}""")]
    public void InvalidFileIsIgnored(string json) => HealthFile.Parse(json).ShouldBeNull();

    [Theory]
    [InlineData(0, 0, "saudável")]
    [InlineData(1, 0, "falha externa")]
    [InlineData(2, 1, "com problema")]
    public void HealthCommandPassesUnlessTheRelayItselfIsBroken(int state, int code, string text)
    {
        var (result, lines) = HealthCommand.Evaluate(Report((HealthState)state), "/estado.json", s_now.AddSeconds(10), _ => true);

        result.ShouldBe(code);
        lines[0].ShouldContain(text);
        lines.ShouldContain(line => line.Contains("teams: Workflow fora", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingStoppedStaleOrDeadRelayFails()
    {
        HealthCommand.Evaluate(null, "/estado.json", s_now, _ => true).Code.ShouldBe(1);
        HealthCommand.Evaluate(Report(HealthState.Healthy) with { Stopped = true }, "/estado.json", s_now, _ => true).Lines[0].ShouldContain("parado");

        var stale = HealthCommand.Evaluate(Report(HealthState.Healthy), "/estado.json", s_now.AddMinutes(2), _ => true);
        stale.Code.ShouldBe(1);
        stale.Lines[0].ShouldContain("travado");

        HealthCommand.Evaluate(Report(HealthState.Healthy), "/estado.json", s_now.AddSeconds(5), _ => false).Lines[0].ShouldContain("encerrado");
    }

    [Fact]
    public void HealthFileComesFromEnvFileOrDefault()
    {
        var env = Path.Combine(_folder.FullName, "relay.env");
        File.WriteAllText(env, $"{HealthOptions.FileVariable}=/var/lib/pocketrelay/health.json\n");

        HealthCommand.ResolveFile(["--health", "--env-file", env]).ShouldBe("/var/lib/pocketrelay/health.json");
        HealthCommand.ResolveFile(["--health"]).ShouldEndWith(Path.Combine("pocketrelay", "health.json"));
    }

    [Fact]
    public async Task WorkerWritesStateAndRenewsWatchdogOnlyWhileTheRelayWorks()
    {
        var file = Path.Combine(_folder.FullName, "health.json");
        var notifier = new RecordingNotifier();
        var registry = new HealthRegistry(TimeProvider.System);
        registry.Report("teams", HealthState.Degraded, "Workflow fora");
        using var worker = Worker(registry, new InMemoryChannelState(), notifier, file);

        (await worker.CheckAsync(CancellationToken.None)).ShouldBe(HealthState.Degraded);
        HealthFile.Read(file).ShouldNotBeNull().Components.ShouldContain(entry => entry.Name == HealthWorker.DatabaseComponent && entry.State == HealthState.Healthy);
        notifier.Messages.ShouldContain(message => message.StartsWith("STATUS=", StringComparison.Ordinal) && message.Contains("teams: Workflow fora", StringComparison.Ordinal));

        var broken = new Mock<IChannelStateStore>();
        _ = broken.Setup(store => store.GetStateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database is locked"));
        using var brokenWorker = Worker(registry, broken.Object, notifier, file);
        (await brokenWorker.CheckAsync(CancellationToken.None)).ShouldBe(HealthState.Unhealthy);
        HealthFile.Read(file).ShouldNotBeNull().State.ShouldBe(HealthState.Unhealthy);
    }

    [Fact]
    public void IntervalShrinksToRenewTheWatchdogThreeTimesPerDeadline()
    {
        var notifier = new RecordingNotifier { WatchdogInterval = TimeSpan.FromSeconds(30) };
        using var worker = Worker(new HealthRegistry(TimeProvider.System), new InMemoryChannelState(), notifier, "/x");
        worker.Interval.ShouldBe(TimeSpan.FromSeconds(10));

        notifier.WatchdogInterval = TimeSpan.FromSeconds(90);
        worker.Interval.ShouldBe(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void NotifierSendsDatagramToTheSystemdSocket()
    {
        var path = Path.Combine(_folder.FullName, "notify.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));

        var notifier = new SystemdNotifier(path, "90000000", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        notifier.Notify("READY=1");

        var buffer = new byte[64];
        Encoding.UTF8.GetString(buffer, 0, listener.Receive(buffer)).ShouldBe("READY=1");
        notifier.WatchdogInterval.ShouldBe(TimeSpan.FromSeconds(90));
        new SystemdNotifier(path, "90000000", "1").WatchdogInterval.ShouldBeNull();
        new SystemdNotifier(null, null, null).Enabled.ShouldBeFalse();
    }

    private static HealthReport Report(HealthState teams) => new(
        "9.9.9",
        4242,
        s_now,
        TimeSpan.FromSeconds(15),
        Stopped: false,
        [new HealthEntry("database", HealthState.Healthy, "ok", s_now), new HealthEntry("teams", teams, "Workflow fora", s_now)]);

    private static HealthWorker Worker(HealthRegistry registry, IChannelStateStore store, RecordingNotifier notifier, string file) =>
        new(registry, new RelayMetrics(), store, notifier, Mock.Of<IHostApplicationLifetime>(), TimeProvider.System,
            TestData.Wrap(TestData.Options(options => options.Health.File = file)), NullLogger<HealthWorker>.Instance);

    private sealed class RecordingNotifier : ISystemdNotifier
    {
        public List<string> Messages { get; } = [];

        public bool Enabled => true;

        public TimeSpan? WatchdogInterval { get; set; }

        public void Notify(string state) => Messages.Add(state);
    }
}
