namespace Deskbridge.Core.Pipeline;

public record PipelineResult(bool Success, string? FailureReason = null)
{
    /// <summary>
    /// The stage stopped because only the person at the keyboard can continue (credentials are
    /// needed). Retrying in the background cannot help.
    /// </summary>
    public bool NeedsUser { get; init; }
}
