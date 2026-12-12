namespace Instagram.BuildingBlocks.Resilience;

public static class Backoff
{
    /// <summary>Exponential backoff with full jitter (AWS architecture blog "Exponential Backoff And Jitter").</summary>
    public static TimeSpan Exponential(int attempt, TimeSpan baseDelay, TimeSpan max)
    {
        var cap = Math.Min(max.TotalMilliseconds, baseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, attempt - 1)));
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * cap);
    }

    public static async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> op, int attempts, TimeSpan baseDelay, Func<Exception, bool> transient, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            try { return await op(ct); }
            catch (Exception ex) when (i < attempts && transient(ex) && !ct.IsCancellationRequested)
            {
                await Task.Delay(Exponential(i, baseDelay, TimeSpan.FromSeconds(10)), ct);
            }
        }
    }
}
