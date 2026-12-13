using Divoom;
using Divoom.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Divoom.Api.Tests;

public sealed class DeviceTimeSyncTests
{
    private WebApplication app = null!;
    private global::FakeClient device = null!;
    private global::ManualTimer timer = null!;

    [SetUp]
    public async Task SetUp()
    {
        device = new global::FakeClient();
        var time = new global::ManualTimeProvider();
        app = ApiHost.Build(["--DIVOOM_API_KEY", "test-key", "--DIVOOM_ADDRESS", "B1:21:81:4B:E6:42"], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IDittoProClient>(device);
            builder.Services.AddSingleton<TimeProvider>(time);
        });
        await app.StartAsync();
        timer = await time.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TearDown]
    public async Task TearDown()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }

    [Test]
    public async Task SyncsEveryHourWithoutRequestsAndContinuesAfterFailure()
    {
        Assert.That(timer.DueTime, Is.EqualTo(TimeSpan.FromHours(1)));
        Assert.That(timer.Period, Is.EqualTo(TimeSpan.FromHours(1)));
        Assert.That(device.CurrentTimes, Is.Zero);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnCurrentTime = _ =>
        {
            failed.TrySetResult();
            return Task.FromException(new IOException("Device unavailable"));
        };
        timer.Tick();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnCurrentTime = _ => { synced.TrySetResult(); return Task.CompletedTask; };
        timer.Tick();
        await synced.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(device.CurrentTimes, Is.EqualTo(2));
        Assert.That(device.Clocks, Is.Zero);
    }

    [Test]
    public async Task ShutdownCancelsActiveSyncAndDisposesTimer()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnCurrentTime = async token =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.TrySetResult(); }
        };
        timer.Tick();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(timer.Disposed, Is.True);
        timer.Tick();
        Assert.That(device.CurrentTimes, Is.EqualTo(1));
    }
}
