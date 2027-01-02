using System.Diagnostics;
using System.Globalization;
using System.Text;
using KugouAvaloniaPlayer.Services;

namespace KaMusic.Desktop.PerfTests;

internal sealed record FrameSample(
    double LayoutDispatchMs,
    double RenderMs,
    long AllocatedBytes)
{
    public double TotalMs => LayoutDispatchMs + RenderMs;
}

internal sealed record ScenarioMetrics(
    string Category,
    string Name,
    string Notes,
    int FrameCount,
    double TotalDurationMs,
    double AvgMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    double AvgLayoutMs,
    double AvgRenderMs,
    double EstFps,
    double AllocKbPerFrame,
    int Gen0,
    int Gen1,
    int Gen2,
    double ManagedMbAfter,
    double WorkingSetMbAfter,
    double ImageCacheMbAfter);

internal sealed record MemoryCheckpoint(
    string Label,
    double ManagedMb,
    double ManagedAfterGcMb,
    double WorkingSetMb,
    double PrivateMb,
    double ImageEncodedMb,
    double ImageDecodedCoverMb,
    double ImageDecodedPortraitMb,
    int Gen0Total,
    int Gen1Total,
    int Gen2Total);

internal sealed class PerfReportBuilder(string suiteName, string materialLabel)
{
    private readonly List<ScenarioMetrics> _scenarios = [];
    private readonly List<MemoryCheckpoint> _checkpoints = [];

    public string SuiteName { get; } = suiteName;
    public string MaterialLabel { get; } = materialLabel;
    public IReadOnlyList<ScenarioMetrics> Scenarios => _scenarios;
    public IReadOnlyList<MemoryCheckpoint> Checkpoints => _checkpoints;

    public void AddScenario(ScenarioMetrics metrics) => _scenarios.Add(metrics);

    public void AddCheckpoint(MemoryCheckpoint checkpoint) => _checkpoints.Add(checkpoint);

    public static ScenarioMetrics Summarize(
        string category,
        string name,
        string notes,
        IReadOnlyList<FrameSample> samples,
        int gen0Delta,
        int gen1Delta,
        int gen2Delta,
        BoundedDiskCachedWebImageLoader? imageLoader)
    {
        if (samples.Count == 0)
        {
            return new ScenarioMetrics(
                category, name, notes, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                gen0Delta, gen1Delta, gen2Delta,
                GC.GetTotalMemory(false) / (1024d * 1024d),
                ReadWorkingSetMb(),
                ReadImageCacheMb(imageLoader));
        }

        var totals = new double[samples.Count];
        double sumTotal = 0;
        double sumLayout = 0;
        double sumRender = 0;
        long sumAlloc = 0;

        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            totals[i] = s.TotalMs;
            sumTotal += s.TotalMs;
            sumLayout += s.LayoutDispatchMs;
            sumRender += s.RenderMs;
            sumAlloc += s.AllocatedBytes;
        }

        Array.Sort(totals);
        var avg = sumTotal / samples.Count;
        var avgLayout = sumLayout / samples.Count;
        var avgRender = sumRender / samples.Count;
        var estFps = avg > 0.001 ? 1000.0 / avg : 0;

        return new ScenarioMetrics(
            category,
            name,
            notes,
            samples.Count,
            sumTotal,
            avg,
            Percentile(totals, 0.50),
            Percentile(totals, 0.95),
            Percentile(totals, 0.99),
            totals[^1],
            avgLayout,
            avgRender,
            estFps,
            (sumAlloc / (double)samples.Count) / 1024.0,
            gen0Delta,
            gen1Delta,
            gen2Delta,
            GC.GetTotalMemory(false) / (1024d * 1024d),
            ReadWorkingSetMb(),
            ReadImageCacheMb(imageLoader));
    }

    public static MemoryCheckpoint CaptureCheckpoint(
        string label,
        BoundedDiskCachedWebImageLoader? imageLoader,
        bool measureAfterGc)
    {
        var managedBefore = GC.GetTotalMemory(false) / (1024d * 1024d);
        var managedAfter = managedBefore;
        if (measureAfterGc)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            managedAfter = GC.GetTotalMemory(true) / (1024d * 1024d);
        }

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return new MemoryCheckpoint(
            label,
            managedBefore,
            managedAfter,
            proc.WorkingSet64 / (1024d * 1024d),
            proc.PrivateMemorySize64 / (1024d * 1024d),
            (imageLoader?.MemoryCacheBytes ?? 0) / (1024d * 1024d),
            (imageLoader?.DecodedCoverCacheBytes ?? 0) / (1024d * 1024d),
            (imageLoader?.DecodedBitmapCacheBytes ?? 0) / (1024d * 1024d),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2));
    }

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## {SuiteName} (`BottomBar={MaterialLabel}`)");
        sb.AppendLine();
        sb.AppendLine("| Category | Scenario | Frames | Avg ms | P50 ms | P95 ms | Max ms | Layout ms | Skia ms | Est FPS | Alloc KB/f | GC (0/1/2) | Heap MB | RSS MB | Notes |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :---: | ---: | ---: | --- |");

        foreach (var s in _scenarios)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {s.Category} | {s.Name} | {s.FrameCount} | {s.AvgMs:F2} | {s.P50Ms:F2} | {s.P95Ms:F2} | {s.MaxMs:F2} | {s.AvgLayoutMs:F2} | {s.AvgRenderMs:F2} | {s.EstFps:F1} | {s.AllocKbPerFrame:F1} | {s.Gen0}/{s.Gen1}/{s.Gen2} | {s.ManagedMbAfter:F1} | {s.WorkingSetMbAfter:F1} | {s.Notes} |"));
        }

        if (_checkpoints.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Memory Checkpoints");
            sb.AppendLine();
            sb.AppendLine("| Stage | Heap MB | Post-GC Heap MB | WorkingSet MB | Img Encoded MB | Img Cover MB | Total GC (0/1/2) |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | :---: |");
            foreach (var cp in _checkpoints)
            {
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {cp.Label} | {cp.ManagedMb:F2} | {cp.ManagedAfterGcMb:F2} | {cp.WorkingSetMb:F2} | {cp.ImageEncodedMb:F2} | {cp.ImageDecodedCoverMb:F2} | {cp.Gen0Total}/{cp.Gen1Total}/{cp.Gen2Total} |"));
            }
        }

        return sb.ToString();
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        var idx = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(idx);
        var hi = (int)Math.Ceiling(idx);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    private static double ReadWorkingSetMb()
    {
        using var proc = Process.GetCurrentProcess();
        return proc.WorkingSet64 / (1024d * 1024d);
    }

    private static double ReadImageCacheMb(BoundedDiskCachedWebImageLoader? loader)
    {
        if (loader is null) return 0;
        var bytes = loader.MemoryCacheBytes + loader.DecodedCoverCacheBytes + loader.DecodedBitmapCacheBytes;
        return bytes / (1024d * 1024d);
    }
}
