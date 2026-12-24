namespace AiGateway.Usage;

internal sealed record UsageOptions
{
    public bool Enabled { get; init; }
    public int RetentionDays { get; init; } = 90;
}
