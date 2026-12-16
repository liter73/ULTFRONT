using Ultfront.Simulation.Application;
using Ultfront.Simulation.Core;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class IntegrationTests
{
    [Fact] public void PausedHostOnlyAdvancesThroughCommandsAndShutsDown()
    {
        using var host = new SimulationHost(42);
        var initial = host.Latest;
        Thread.Sleep(50);
        Assert.Equal(0, host.Latest.Simulation.Time.Hour);
        host.Step();
        Assert.True(SpinWait.SpinUntil(() => host.Latest.Simulation.Time.Hour == 1, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, initial.Simulation.Time.Hour);
        host.SetSpeed(16);
        Assert.True(SpinWait.SpinUntil(() => host.Latest.Simulation.Time.Hour >= 3, TimeSpan.FromSeconds(5)));
        host.SetSpeed(0);
        Assert.True(SpinWait.SpinUntil(() => host.Latest.Speed == 0, TimeSpan.FromSeconds(5)));
        long pausedHour = host.Latest.Simulation.Time.Hour;
        Thread.Sleep(100);
        Assert.Equal(pausedHour, host.Latest.Simulation.Time.Hour);
        host.Send(new(new(1), new ScheduleMarker(new(pausedHour + 1), SimulationPhase.Publish, "host integration")));
        host.Step();
        Assert.True(SpinWait.SpinUntil(() => host.Latest.Simulation.Time.Hour == pausedHour + 1, TimeSpan.FromSeconds(5)));
        Assert.Contains(host.Latest.Simulation.RecentEvents, x => x.Message == "host integration" && x.Code == "marker.completed");
    }
    [Fact] public void HostRejectsInvalidSpeedAndUseAfterDispose()
    {
        var host = new SimulationHost(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => host.SetSpeed(3));
        host.Dispose(); host.Dispose();
        Assert.Throws<ObjectDisposedException>(host.Step);
    }
    [Fact] public void SimulationSourcesCompileWithoutGodot()
    {
        // src/Simulation is compiled straight into this test assembly; a Godot reference would not even build here.
        Assert.DoesNotContain(typeof(SimulationSession).Assembly.GetReferencedAssemblies(), x => x.Name!.Contains("Godot", StringComparison.OrdinalIgnoreCase));
    }
}
