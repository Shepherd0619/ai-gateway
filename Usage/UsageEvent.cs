namespace AiGateway.Usage;

internal sealed class UsageEvent
{
    public long Id { get; set; }
    public long StartedAtMs { get; set; }
    public Guid? KeyId { get; set; }
    public string Provider { get; set; } = "";
    public string? Alias { get; set; }
    public string? Model { get; set; }
    public int? UpstreamStatus { get; set; }
    public string Outcome { get; set; } = "";
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
}
