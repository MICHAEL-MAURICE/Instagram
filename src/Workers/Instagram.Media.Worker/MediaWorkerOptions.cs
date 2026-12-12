namespace Instagram.Media.Worker;

public sealed class MediaWorkerOptions
{
    public ushort Concurrency { get; set; } = 2;
    public string? ClamAvHost { get; set; }
    public int ClamAvPort { get; set; } = 3310;
    public string ModerationReviewKeywords { get; set; } = "review-me,nsfw"; // comma-separated (binder appends to array defaults)
    public string ModerationBlockKeywords { get; set; } = "block-me";
    public string WorkDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "ig-media");
    /// <summary>Failure injection (scenario 6): terminate the process right after this step is checkpointed.</summary>
    public string? CrashAfterStep { get; set; }
}
