using System.Reflection;
using Jarvis.Application.Ports;
using Jarvis.Core;
using Jarvis.Host;
using Jarvis.Infrastructure.Capabilities;
using Jarvis.Infrastructure.Platform;

namespace Jarvis.Infrastructure.Tests;

public class DependencyDirectionTests
{
    private static IEnumerable<string> References(Assembly a) => a.GetReferencedAssemblies().Select(r => r.Name!);

    [Fact]
    public void Dependencies_point_inward_only()
    {
        var core = typeof(Timestamp).Assembly;
        var application = typeof(IClock).Assembly;
        var infrastructure = typeof(SystemClock).Assembly;
        var host = typeof(Program).Assembly;

        Assert.DoesNotContain(References(core), n => n is "Jarvis.Application" or "Jarvis.Infrastructure" or "Jarvis.Host");
        Assert.DoesNotContain(References(application), n => n is "Jarvis.Infrastructure" or "Jarvis.Host");
        Assert.Contains("Jarvis.Core", References(application));
        Assert.DoesNotContain(References(infrastructure), n => n == "Jarvis.Host");
        Assert.Contains("Jarvis.Application", References(infrastructure));
        Assert.Contains("Jarvis.Infrastructure", References(host));
    }

    [Fact]
    public void Core_and_Application_hold_no_windows_specific_concepts()
    {
        foreach (var assembly in new[] { typeof(Timestamp).Assembly, typeof(IClock).Assembly })
        {
            Assert.DoesNotContain(assembly.GetTypes(), t => t.Name.Contains("SystemStatus") || t.Name.Contains("Windows") || t.Name.Contains("Drive"));
            Assert.DoesNotContain(References(assembly), n => n.Contains("Win32") || n.Contains("Registry") || n.Contains("Management"));
        }
    }

    [Fact]
    public void Infrastructure_adds_no_new_external_packages()
    {
        var allowed = new[] { "Jarvis.Core", "Jarvis.Application", "Jarvis.Brain", "Jarvis.Memory", "Jarvis.Scheduling", "Jarvis.Intelligence", "Jarvis.Agents", "Jarvis.Voice" };
        var external = References(typeof(SystemClock).Assembly)
            .Where(n => !allowed.Contains(n) && !n.StartsWith("System.", StringComparison.Ordinal) && n != "netstandard" && n != "mscorlib" && n != "Microsoft.Win32.Primitives" && n != "Microsoft.Data.Sqlite" && n != "Telegram.Bot" && n != "Microsoft.Playwright" && n != "System.Speech" && n != "Microsoft.CSharp" && n != "UIAutomationClient" && n != "UIAutomationTypes" && n != "WindowsBase" && n != "PresentationCore" && n != "Microsoft.Windows.SDK.NET");
        Assert.Empty(external);
    }
}

public class ClockAndIdentityTests
{
    [Fact]
    public void Clock_returns_sensible_utc_timestamps_that_do_not_go_backwards()
    {
        var clock = new SystemClock();
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var first = clock.Now();
        var second = clock.Now();
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Assert.InRange(first.Value, before, after);
        Assert.True(second.CompareTo(first) >= 0);
        Assert.True(first.Value > new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void Identity_generator_returns_valid_typed_identities_of_every_kind()
    {
        IIdentityGenerator ids = new GuidIdentityGenerator();
        Assert.StartsWith("task-", ids.NewTaskId().Value);
        Assert.StartsWith("exec-", ids.NewExecutionAttemptId().Value);
        Assert.StartsWith("op-", ids.NewOperationId().Value);
        Assert.StartsWith("opattempt-", ids.NewOperationAttemptId().Value);
        Assert.StartsWith("msg-", ids.NewMessageId().Value);
        Assert.StartsWith("evt-", ids.NewEventId().Value);
        Assert.StartsWith("corr-", ids.NewCorrelationId().Value);
        Assert.StartsWith("caus-", ids.NewCausationId().Value);
    }

    [Fact]
    public void Identities_are_unique_across_many_calls_and_kinds()
    {
        IIdentityGenerator ids = new GuidIdentityGenerator();
        var values = new List<string>();
        for (var i = 0; i < 500; i++)
        {
            values.Add(ids.NewTaskId().Value);
            values.Add(ids.NewOperationId().Value);
            values.Add(ids.NewOperationAttemptId().Value);
            values.Add(ids.NewMessageId().Value);
            values.Add(ids.NewCorrelationId().Value);
        }

        Assert.Equal(values.Count, values.Distinct().Count());
    }

    [Fact]
    public void Identity_generator_implements_every_port_method()
    {
        var port = typeof(IIdentityGenerator).GetMethods();
        var implementation = typeof(GuidIdentityGenerator).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(port.Select(m => m.Name).Order(), implementation.Select(m => m.Name).Order());
    }
}

public class SystemStatusTests
{
    private static SystemStatus Sample(long total = 16_000, long available = 4_000) =>
        SystemStatus.Create("PC", "Windows", 8, total, available, TimeSpan.FromHours(30),
            [DriveStatus.Create("C:\\", 1_000, 250), DriveStatus.Create("D:\\", 2_000, 2_000)]);

    [Fact]
    public void Memory_formulas_are_consistent()
    {
        var s = Sample();
        Assert.Equal(12_000, s.UsedMemoryBytes);
        Assert.Equal(s.TotalMemoryBytes, s.UsedMemoryBytes + s.AvailableMemoryBytes);
        Assert.Equal(75.0, s.MemoryUsedPercent, 6);
    }

    [Fact]
    public void Drive_formulas_are_consistent()
    {
        var c = DriveStatus.Create("C:\\", 1_000, 250);
        Assert.Equal(750, c.UsedBytes);
        Assert.Equal(75.0, c.UsedPercent, 6);
        Assert.Equal(0.0, DriveStatus.Create("D:\\", 2_000, 2_000).UsedPercent, 6);
        Assert.Equal(100.0, DriveStatus.Create("E:\\", 10, 0).UsedPercent, 6);
        Assert.Equal(0.0, DriveStatus.Create("F:\\", 0, 0).UsedPercent, 6);
    }

    [Fact]
    public void Impossible_readings_are_rejected_not_repaired()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DriveStatus.Create("C:\\", 100, 101));
        Assert.Throws<ArgumentOutOfRangeException>(() => DriveStatus.Create("C:\\", -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Sample(total: 100, available: 101));
        Assert.Throws<ArgumentOutOfRangeException>(() => SystemStatus.Create("PC", "Windows", 0, 1, 1, TimeSpan.Zero, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => SystemStatus.Create("PC", "Windows", 1, 1, 1, TimeSpan.FromSeconds(-1), []));
        Assert.Throws<ArgumentException>(() => SystemStatus.Create(" ", "Windows", 1, 1, 1, TimeSpan.Zero, []));
    }

    [Fact]
    public void The_result_is_immutable_and_read_only()
    {
        foreach (var type in new[] { typeof(SystemStatus), typeof(DriveStatus) })
        {
            Assert.DoesNotContain(type.GetProperties(), p => p.SetMethod is { IsPublic: true } set && !IsInitOnly(set));
            Assert.Empty(type.GetConstructors());
        }
    }

    private static bool IsInitOnly(MethodInfo set) =>
        set.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit");

    [Fact]
    public void The_capability_exposes_only_a_read_operation()
    {
        var methods = typeof(ISystemStatusProvider).GetMethods();
        Assert.Equal(["Read"], methods.Select(m => m.Name).ToArray());
        Assert.Empty(typeof(ISystemStatusProvider).GetProperties());
        Assert.Equal(typeof(SystemStatus), methods[0].ReturnType);
        Assert.Empty(methods[0].GetParameters());
    }

    [Fact]
    public void A_real_reading_on_windows_satisfies_every_invariant()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var s = new WindowsSystemStatusProvider().Read();
        Assert.False(string.IsNullOrWhiteSpace(s.MachineName));
        Assert.False(string.IsNullOrWhiteSpace(s.OperatingSystem));
        Assert.True(s.LogicalProcessors >= 1);
        Assert.True(s.TotalMemoryBytes > 0);
        Assert.InRange(s.AvailableMemoryBytes, 0, s.TotalMemoryBytes);
        Assert.Equal(s.TotalMemoryBytes, s.UsedMemoryBytes + s.AvailableMemoryBytes);
        Assert.InRange(s.MemoryUsedPercent, 0.0, 100.0);
        Assert.True(s.Uptime > TimeSpan.Zero);
        Assert.NotEmpty(s.Drives);
        Assert.All(s.Drives, d =>
        {
            Assert.InRange(d.FreeBytes, 0, d.TotalBytes);
            Assert.Equal(d.TotalBytes, d.UsedBytes + d.FreeBytes);
            Assert.InRange(d.UsedPercent, 0.0, 100.0);
            Assert.EndsWith("\\", d.Name);
        });
        Assert.Equal(s.Drives.Count, s.Drives.Select(d => d.Name).Distinct().Count());
    }

    [Fact]
    public void Two_real_readings_show_uptime_moving_forward()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var provider = new WindowsSystemStatusProvider();
        var first = provider.Read();
        var second = provider.Read();
        Assert.True(second.Uptime >= first.Uptime);
        Assert.Equal(first.TotalMemoryBytes, second.TotalMemoryBytes);
        Assert.Equal(first.MachineName, second.MachineName);
    }
}

public class FormatterAndHostTests
{
    private static SystemStatus Sample() =>
        SystemStatus.Create("TESTPC", "Windows 99", 12, 17_179_869_184, 4_294_967_296, TimeSpan.FromHours(50).Add(TimeSpan.FromMinutes(7)),
            [DriveStatus.Create("C:\\", 1_073_741_824_000, 536_870_912_000)]);

    private sealed class FixedClock : IClock
    {
        public Timestamp Now() => new(new DateTimeOffset(2026, 10, 10, 12, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }

    private sealed class FakeProvider(SystemStatus? status, Exception? failure = null) : ISystemStatusProvider
    {
        public SystemStatus Read() => failure is null ? status! : throw failure;
    }

    [Fact]
    public void Formatter_shows_every_collected_value()
    {
        var text = SystemStatusFormatter.Format(Sample());
        Assert.Contains("Machine: TESTPC", text);
        Assert.Contains("OS: Windows 99", text);
        Assert.Contains("12 logical processors", text);
        Assert.Contains("Uptime: 2d 2h 7m", text);
        Assert.Contains("Used: 12.0 GiB (75.0%)", text);
        Assert.Contains("Available: 4.0 GiB", text);
        Assert.Contains("Total: 16.0 GiB", text);
        Assert.Contains("C:\\", text);
        Assert.Contains("500.0 GiB used of 1000.0 GiB (50.0%), 500.0 GiB free", text);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KiB")]
    [InlineData(1_572_864, "1.5 MiB")]
    public void Byte_formatting_is_readable(long bytes, string expected) =>
        Assert.Equal(expected, SystemStatusFormatter.FormatBytes(bytes));

    [Fact]
    public void Host_status_command_prints_the_capability_result_and_returns_zero()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = Program.Run(["status"], new FixedClock(), new FakeProvider(Sample()), output, error);
        Assert.Equal(0, code);
        Assert.Contains("JARVIS v0.1", output.ToString());
        Assert.Contains("Time (UTC): 2026-10-10 12:30:00", output.ToString());
        Assert.Contains("Machine: TESTPC", output.ToString());
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public void Host_with_no_command_shows_help_and_returns_zero()
    {
        var output = new StringWriter();
        var code = Program.Run([], new FixedClock(), new FakeProvider(null, new InvalidOperationException()), output, new StringWriter());
        Assert.Equal(0, code);
        Assert.Contains("JARVIS v0.1", output.ToString());
        Assert.Contains("status", output.ToString());
    }

    [Fact]
    public void Host_returns_non_zero_for_a_real_failure_and_for_an_unknown_command()
    {
        var error = new StringWriter();
        var failed = Program.Run(["status"], new FixedClock(), new FakeProvider(null, new PlatformNotSupportedException("not windows")), new StringWriter(), error);
        Assert.Equal(1, failed);
        Assert.Contains("not windows", error.ToString());

        var unknown = Program.Run(["nonsense"], new FixedClock(), new FakeProvider(Sample()), new StringWriter(), new StringWriter());
        Assert.Equal(2, unknown);
    }
}
