using System.IO;

namespace NodeDir.Desktop.Tests;

public sealed class PreviewRunnerTests
{
    [Fact]
    public async Task LatestPreviewCanFinishWhileSupersededIoIsStillBlocked()
    {
        var runner = new PreviewRunner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var old = new CancellationTokenSource();
        var slow = runner.RunAsync(_ =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return "old";
        }, old.Token);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            old.Cancel();
            var latest = await runner.RunAsync(_ => "new", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("new", latest);
            Assert.False(slow.IsCompleted);
        }
        finally
        {
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow);
        }
    }

    [Fact]
    public async Task RunnerPreservesWorkerErrorsAndRecoversForNewRequests()
    {
        var runner = new PreviewRunner();
        var error = new IOException("Cannot read folder.");
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() =>
            runner.RunAsync<int>(_ => throw error, CancellationToken.None)));
        Assert.Equal(1, await runner.RunAsync(_ => 1, CancellationToken.None));
    }
}
