using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using AiGateway.Usage;

namespace AiGateway.Authentication;

internal sealed class GatewayApiKey
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[] TokenHash { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public string? LastUsedIp { get; set; }
}

internal sealed class GatewayKeyDbContext(DbContextOptions<GatewayKeyDbContext> options) : DbContext(options)
{
    public DbSet<GatewayApiKey> Keys => Set<GatewayApiKey>();
    public DbSet<UsageEvent> UsageEvents => Set<UsageEvent>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        var utc = new ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        var entity = builder.Entity<GatewayApiKey>();
        entity.ToTable("gateway_api_keys");
        entity.HasKey(k => k.Id);
        entity.Property(k => k.Id).HasColumnName("id");
        entity.Property(k => k.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
        entity.Property(k => k.TokenHash).HasColumnName("token_hash").HasMaxLength(32).IsRequired();
        entity.Property(k => k.CreatedAt).HasColumnName("created_at").HasConversion(utc);
        entity.Property(k => k.ExpiresAt).HasColumnName("expires_at").HasConversion(utc);
        entity.Property(k => k.RevokedAt).HasColumnName("revoked_at").HasConversion(utc);
        entity.Property(k => k.LastUsedAt).HasColumnName("last_used_at").HasConversion(utc);
        entity.Property(k => k.LastUsedIp).HasColumnName("last_used_ip").HasMaxLength(45);
        entity.HasIndex(k => new { k.CreatedAt, k.Id });

        var usage = builder.Entity<UsageEvent>();
        usage.ToTable("usage_events");
        usage.HasKey(e => e.Id);
        usage.Property(e => e.Id).HasColumnName("id");
        usage.Property(e => e.StartedAtMs).HasColumnName("started_at_ms");
        usage.Property(e => e.KeyId).HasColumnName("key_id");
        usage.Property(e => e.Provider).HasColumnName("provider").HasMaxLength(100).IsRequired();
        usage.Property(e => e.Alias).HasColumnName("alias").HasMaxLength(200);
        usage.Property(e => e.Model).HasColumnName("model").HasMaxLength(500);
        usage.Property(e => e.UpstreamStatus).HasColumnName("upstream_status");
        usage.Property(e => e.Outcome).HasColumnName("outcome").HasMaxLength(32).IsRequired();
        usage.Property(e => e.InputTokens).HasColumnName("input_tokens");
        usage.Property(e => e.OutputTokens).HasColumnName("output_tokens");
        usage.HasIndex(e => e.StartedAtMs);
        usage.HasIndex(e => new { e.Provider, e.StartedAtMs });
    }
}
