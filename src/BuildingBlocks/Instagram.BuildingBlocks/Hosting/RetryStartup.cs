using Microsoft.Extensions.Logging;

namespace Instagram.BuildingBlocks.Hosting;

public static class RetryStartup
{
    /// <summary>Retries a startup dependency (migrations, bucket creation) while infrastructure is still booting.</summary>
    public static async Task RunAsync(Func<Task> action, ILogger logger, string what, int attempts = 40)
    {
        for (var i = 1; ; i++)
        {
            try { await action(); return; }
            catch (Exception ex) when (i < attempts)
            {
                logger.LogWarning("Startup step '{What}' failed (attempt {Attempt}): {Message}", what, i, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, i * 1.5)));
            }
        }
    }
}
