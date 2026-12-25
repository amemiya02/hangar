using System.Diagnostics;
using System.Security.AccessControl;
using Hangar.App.Services;

namespace Hangar.App.Tests;

public sealed class SingleInstanceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hangar-app-test-{Guid.NewGuid():N}");

    /// <summary>Another process, as far as a mutex is concerned: its owner is a thread.</summary>
    private static InstanceClaim ClaimElsewhere(string root, int? replacedProcessId = null, TimeSpan? timeout = null)
    {
        InstanceClaim result = default;
        var thread = new Thread(() =>
        {
            result = SingleInstance.Claim(root, replacedProcessId, timeout ?? Timeout, out var instance);
            instance?.Dispose();
        });
        thread.Start();
        thread.Join();
        return result;
    }

    [Fact]
    public void ASecondStartForTheSameRootActivatesTheFirst()
    {
        using var activated = new SemaphoreSlim(0);
        Assert.Equal(InstanceClaim.First, SingleInstance.Claim(_root, null, Timeout, out var first));
        using (first)
        {
            first!.Listen(() => activated.Release());

            Assert.Equal(InstanceClaim.HandedOver, ClaimElsewhere(_root.ToUpperInvariant() + @"\"));
            Assert.True(activated.Wait(Timeout));
            Assert.Equal(InstanceClaim.HandedOver, ClaimElsewhere(_root));
            Assert.True(activated.Wait(Timeout));

            Assert.Equal(InstanceClaim.First, ClaimElsewhere(_root + "-other"));
            Assert.Equal(0, activated.CurrentCount);
        }

        Assert.Equal(InstanceClaim.First, ClaimElsewhere(_root));
    }

    [Fact]
    public void AStartIsNotLostWhileTheFirstInstanceIsStillStarting()
    {
        using var activated = new SemaphoreSlim(0);
        SingleInstance.Claim(_root, null, Timeout, out var first);
        using (first)
        {
            Assert.Equal(InstanceClaim.HandedOver, ClaimElsewhere(_root));

            first!.Listen(() => activated.Release());

            Assert.True(activated.Wait(Timeout));
        }
    }

    [Fact]
    public void ACrashedInstanceDoesNotBlockTheNextStart()
    {
        var crashed = new Thread(() => SingleInstance.Claim(_root, null, Timeout, out _));
        crashed.Start();
        crashed.Join();

        Assert.Equal(InstanceClaim.First, ClaimElsewhere(_root));
    }

    [Fact]
    public void AnInstanceThatMayNotBeSignalledIsReported()
    {
        // What a normal start meets when Hangar runs as administrator.
        var nobody = new MutexSecurity();
        nobody.SetSecurityDescriptorSddlForm("D:");
        using var elevated = MutexAcl.Create(false, SingleInstance.NameFor(_root), out _, nobody);

        Assert.Equal(InstanceClaim.Unreachable, ClaimElsewhere(_root));
    }

    [Fact]
    public void AReplacementWaitsUntilThePreviousProcessHasExited()
    {
        using var previous = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true })!;
        try
        {
            Assert.Equal(InstanceClaim.PreviousStillRunning, ClaimElsewhere(_root, previous.Id, TimeSpan.FromMilliseconds(300)));

            var clock = Stopwatch.StartNew();
            using var stop = new Timer(_ => previous.Kill(), null, 700, System.Threading.Timeout.Infinite);
            Assert.Equal(InstanceClaim.First, ClaimElsewhere(_root, previous.Id));
            Assert.InRange(clock.ElapsedMilliseconds, 600, 15_000);

            Assert.Equal(InstanceClaim.First, ClaimElsewhere(_root, previous.Id));
        }
        finally
        {
            previous.Kill();
        }
    }
}
