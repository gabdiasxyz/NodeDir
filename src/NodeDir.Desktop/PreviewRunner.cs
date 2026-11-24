namespace NodeDir.Desktop;

internal sealed class PreviewRunner
{
    // One blocked filesystem call must not stop the next preview; cap outstanding calls.
    private readonly SemaphoreSlim _workers = new(2);

    public async Task<T> RunAsync<T>(Func<CancellationToken, T> evaluate, CancellationToken cancellationToken)
    {
        await _workers.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await Task.Run(() => evaluate(cancellationToken), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            _workers.Release();
        }
    }
}