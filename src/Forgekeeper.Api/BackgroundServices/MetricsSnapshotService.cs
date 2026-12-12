using Forgekeeper.Core.Enums;
using Forgekeeper.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Forgekeeper.Api.BackgroundServices;

/// <summary>Cached DB-derived gauges served by /metrics (issue #112).</summary>
public sealed record MetricsSnapshot
{
    public long MmfModels { get; init; }
    public long ManualModels { get; init; }
    public long Creators { get; init; }
    public long Files { get; init; }
    public long LibrarySizeBytes { get; init; }
    public long Thumbnails { get; init; }
    public long Printed { get; init; }
    public long HashedFiles { get; init; }
    public IReadOnlyDictionary<string, long> IssuesByType { get; init; } = new Dictionary<string, long>();
    public long DismissedIssues { get; init; }
    public DateTime RefreshedAtUtc { get; init; }
    public double RefreshDurationSeconds { get; init; }
}

/// <summary>
/// Refreshes expensive DB gauges in the background so /metrics never touches the database.
/// The loop is sequential, so refreshes can never overlap. Each refresh has its own timeout.
/// Config: <c>Metrics:RefreshIntervalSeconds</c> (default 60), <c>Metrics:RefreshTimeoutSeconds</c> (default 120).
/// </summary>
public class MetricsSnapshotService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<MetricsSnapshotService> _logger;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _timeout;
    private volatile MetricsSnapshot? _current;
    private long _failures;

    public MetricsSnapshotService(IServiceProvider services, IConfiguration config, ILogger<MetricsSnapshotService> logger)
    {
        _services = services;
        _logger = logger;
        _interval = TimeSpan.FromSeconds(Math.Max(5, config.GetValue("Metrics:RefreshIntervalSeconds", 60)));
        _timeout = TimeSpan.FromSeconds(Math.Max(5, config.GetValue("Metrics:RefreshTimeoutSeconds", 120)));
    }

    /// <summary>Latest snapshot, or null before the first successful refresh.</summary>
    public MetricsSnapshot? Current => _current;
    public long RefreshFailures => Interlocked.Read(ref _failures);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshOnceAsync(stoppingToken);
            try { await Task.Delay(_interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Runs one refresh; never throws (except on shutdown cancellation, which is swallowed).</summary>
    public async Task<bool> RefreshOnceAsync(CancellationToken stoppingToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cts.CancelAfter(_timeout);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
            var snap = await ComputeAsync(db, cts.Token);
            _current = snap with { RefreshedAtUtc = DateTime.UtcNow, RefreshDurationSeconds = sw.Elapsed.TotalSeconds };
            _logger.LogDebug("Metrics snapshot refreshed in {Elapsed}ms", sw.ElapsedMilliseconds);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failures);
            _logger.LogWarning(ex, "Metrics snapshot refresh failed after {Elapsed}ms (timeout {Timeout}s); serving previous values",
                sw.ElapsedMilliseconds, _timeout.TotalSeconds);
            return false;
        }
    }

    public static async Task<MetricsSnapshot> ComputeAsync(ForgeDbContext db, CancellationToken ct)
    {
        // One pass over models for count / size / thumbnails, grouped by source (was 4 separate scans).
        var bySource = await db.Models.AsNoTracking()
            .GroupBy(m => m.Source)
            .Select(g => new
            {
                Source = g.Key,
                Count = g.Count(),
                Size = g.Sum(m => m.TotalSizeBytes),
                Thumbs = g.Count(m => m.ThumbnailPath != null),
            })
            .ToListAsync(ct);

        var printed = await db.Models.AsNoTracking()
            .CountAsync(m => m.PrintHistory != null && m.PrintHistory.Count > 0, ct);
        var creators = await db.Creators.CountAsync(ct);
        var files = await db.Variants.CountAsync(ct);
        var hashed = await db.Variants.CountAsync(v => v.FileHash != null && v.FileHash != "sha256:missing", ct);
        var issues = await db.FileIssues.AsNoTracking()
            .Where(x => !x.Dismissed)
            .GroupBy(x => x.IssueType)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var dismissed = await db.FileIssues.CountAsync(x => x.Dismissed, ct);

        return new MetricsSnapshot
        {
            MmfModels = bySource.FirstOrDefault(x => x.Source == SourceType.Mmf)?.Count ?? 0,
            ManualModels = bySource.FirstOrDefault(x => x.Source == SourceType.Manual)?.Count ?? 0,
            LibrarySizeBytes = bySource.Sum(x => x.Size),
            Thumbnails = bySource.Sum(x => (long)x.Thumbs),
            Printed = printed,
            Creators = creators,
            Files = files,
            HashedFiles = hashed,
            IssuesByType = issues.ToDictionary(x => x.Type, x => (long)x.Count),
            DismissedIssues = dismissed,
        };
    }
}
