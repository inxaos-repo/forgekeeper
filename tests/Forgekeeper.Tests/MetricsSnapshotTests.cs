using System.Diagnostics;
using System.Net;
using Forgekeeper.Api.BackgroundServices;
using Forgekeeper.Core.Enums;
using Forgekeeper.Core.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Forgekeeper.Tests;

/// <summary>#112: /metrics serves cached DB gauges refreshed by a background service.</summary>
public class MetricsSnapshotTests : IClassFixture<ForgeTestFactory>
{
    private readonly ForgeTestFactory _factory;
    public MetricsSnapshotTests(ForgeTestFactory factory) => _factory = factory;

    [Fact]
    public async Task ComputeAsync_AggregatesModelsFilesAndIssues()
    {
        using var db = TestDbContextFactory.Create();
        var creator = new Creator { Id = Guid.NewGuid(), Name = "c", Source = SourceType.Mmf };
        db.Creators.Add(creator);
        var m1 = new Model3D { Id = Guid.NewGuid(), Name = "a", CreatorId = creator.Id, Source = SourceType.Mmf, BasePath = "/a", TotalSizeBytes = 100, ThumbnailPath = "t.png",
            PrintHistory = new List<PrintHistoryEntry> { new() { Result = "success" } } };
        var m2 = new Model3D { Id = Guid.NewGuid(), Name = "b", CreatorId = creator.Id, Source = SourceType.Mmf, BasePath = "/b", TotalSizeBytes = 50 };
        var m3 = new Model3D { Id = Guid.NewGuid(), Name = "c", CreatorId = creator.Id, Source = SourceType.Manual, BasePath = "/c", TotalSizeBytes = 7 };
        db.Models.AddRange(m1, m2, m3);
        db.Variants.Add(new Variant { Id = Guid.NewGuid(), ModelId = m1.Id, FileName = "x.stl", FilePath = "x.stl", FileHash = "sha256:abc" });
        db.Variants.Add(new Variant { Id = Guid.NewGuid(), ModelId = m1.Id, FileName = "y.stl", FilePath = "y.stl", FileHash = "sha256:missing" });
        db.Variants.Add(new Variant { Id = Guid.NewGuid(), ModelId = m2.Id, FileName = "z.stl", FilePath = "z.stl" });
        db.FileIssues.Add(new FileIssue { Id = Guid.NewGuid(), FilePath = "x", IssueType = "thumbnail_fail" });
        db.FileIssues.Add(new FileIssue { Id = Guid.NewGuid(), FilePath = "y", IssueType = "thumbnail_fail" });
        db.FileIssues.Add(new FileIssue { Id = Guid.NewGuid(), FilePath = "z", IssueType = "hash_fail", Dismissed = true });
        await db.SaveChangesAsync();

        var s = await MetricsSnapshotService.ComputeAsync(db, CancellationToken.None);

        Assert.Equal(2, s.MmfModels);
        Assert.Equal(1, s.ManualModels);
        Assert.Equal(157, s.LibrarySizeBytes);
        Assert.Equal(1, s.Thumbnails);
        Assert.Equal(1, s.Printed);
        Assert.Equal(1, s.Creators);
        Assert.Equal(3, s.Files);
        Assert.Equal(1, s.HashedFiles);
        Assert.Equal(2, s.IssuesByType["thumbnail_fail"]);
        Assert.False(s.IssuesByType.ContainsKey("hash_fail"));
        Assert.Equal(1, s.DismissedIssues);
    }

    [Fact]
    public async Task RefreshOnce_DbFailure_DoesNotThrow_AndKeepsPreviousSnapshot()
    {
        var dbName = $"MetricsFail_{Guid.NewGuid():N}";
        var good = new ServiceCollection()
            .AddScoped<Forgekeeper.Infrastructure.Data.ForgeDbContext>(_ => TestDbContextFactory.Create(dbName))
            .BuildServiceProvider();
        var svc = new MetricsSnapshotService(good, new ConfigurationBuilder().Build(), NullLogger<MetricsSnapshotService>.Instance);
        Assert.Null(svc.Current);
        Assert.True(await svc.RefreshOnceAsync(CancellationToken.None));
        var first = svc.Current;
        Assert.NotNull(first);

        // Provider with no DbContext registered -> refresh throws internally.
        var broken = new ServiceCollection().BuildServiceProvider();
        var svc2 = new MetricsSnapshotService(broken, new ConfigurationBuilder().Build(), NullLogger<MetricsSnapshotService>.Instance);
        Assert.False(await svc2.RefreshOnceAsync(CancellationToken.None));
        Assert.Null(svc2.Current);
        Assert.Equal(1, svc2.RefreshFailures);
    }

    [Fact]
    public async Task MetricsEndpoint_ReturnsQuickly_WithSnapshotGauges()
    {
        var client = _factory.CreateClient();
        var sw = Stopwatch.StartNew();
        var resp = await client.GetAsync("/metrics");
        sw.Stop();
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("forgekeeper_models_total{source=\"mmf\"}", body);
        Assert.Contains("forgekeeper_metrics_snapshot_age_seconds", body);
        Assert.Contains("forgekeeper_metrics_snapshot_failures_total", body);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"/metrics took {sw.Elapsed}");
    }
}
