using m4d.Services;
using m4d.Services.Diagnostics;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// Memory: a GC snapshot taken as the page loads, forced collections, and memory dumps
/// (architecture/runbooks/capture-memory-diagnostics.md). Every action redirects back here.
/// </summary>
public class MemoryController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<MemoryController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/Memory
    public ActionResult Index()
    {
        ViewBag.RecentDumps = GcDiagnostics.GetRecentDumps();
        return View(GcDiagnostics.CaptureSnapshot());
    }

    //
    // POST: /Admin/Memory/CaptureGcSnapshot
    // The Memory page shows a fresh snapshot anyway; this also writes one to the log
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult CaptureGcSnapshot()
    {
        var snapshot = GcDiagnostics.CaptureSnapshot();
        Logger.LogInformation("GC Snapshot captured: TotalMemory={TotalMB:F2}MB, Heap={HeapMB:F2}MB, Fragmented={FragMB:F2}MB, " +
            "Gen0={Gen0}, Gen1={Gen1}, Gen2={Gen2}, WorkingSet={WorkingSetMB:F2}MB, MemoryLoad={LoadPct:F1}%",
            snapshot.TotalMemoryMB, snapshot.HeapSizeMB, snapshot.FragmentedMB,
            snapshot.Gen0Collections, snapshot.Gen1Collections, snapshot.Gen2Collections,
            snapshot.WorkingSetMB, snapshot.MemoryLoadPercent);

        // The page takes its own snapshot when it loads, so say what this one logged
        TempData["Message"] =
            $"GC snapshot logged at {snapshot.CapturedAt:HH:mm:ss.fff}: managed {snapshot.TotalMemoryMB:F2} MB, " +
            $"heap {snapshot.HeapSizeMB:F2} MB, working set {snapshot.WorkingSetMB:F2} MB, " +
            $"Gen2 collections {snapshot.Gen2Collections}. The table below is a newer snapshot.";
        return RedirectToAction(nameof(Index));
    }

    //
    // POST: /Admin/Memory/ForceGarbageCollection
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult ForceGarbageCollection()
    {
        var (before, after, memoryDelta) = GcDiagnostics.ForceCollectionWithMetrics();

        var deltaMB = memoryDelta / (1024.0 * 1024.0);
        Logger.LogWarning("Forced GC: Before={BeforeMB:F2}MB, After={AfterMB:F2}MB, Delta={DeltaMB:F2}MB",
            before.TotalMemoryMB, after.TotalMemoryMB, deltaMB);

        TempData["Message"] =
            $"Forced GC: managed memory went from {before.TotalMemoryMB:F2} MB to {after.TotalMemoryMB:F2} MB " +
            (memoryDelta >= 0 ? $"(freed {deltaMB:F2} MB)." : $"(up {-deltaMB:F2} MB).");
        return RedirectToAction(nameof(Index));
    }

    //
    // POST: /Admin/Memory/CreateDump
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> CreateDump(DumpType dumpType = DumpType.Heap, bool download = false)
    {
        Logger.LogWarning("Memory dump requested: Type={DumpType}, Download={Download}", dumpType, download);

        var result = await GcDiagnostics.CreateDumpAsync(dumpType: dumpType);

        if (result.Success && download && result.FilePath != null && System.IO.File.Exists(result.FilePath))
        {
            Logger.LogInformation("Memory dump created and downloading: {FilePath} ({SizeMB:F2} MB)",
                result.FilePath, result.FileSizeMB);

            return PhysicalFile(result.FilePath, "application/octet-stream", result.FileName);
        }

        if (result.Success)
        {
            Logger.LogInformation("Memory dump created: {FilePath} ({SizeMB:F2} MB)",
                result.FilePath, result.FileSizeMB);
            TempData["Message"] =
                $"{result.DumpType} dump created: {result.FilePath} ({result.FileSizeMB:F2} MB). Download it from Recent dumps.";
        }
        else
        {
            Logger.LogError("Memory dump failed: {Error}", result.ErrorMessage);
            TempData["ErrorMessage"] = $"Memory dump failed: {result.ErrorMessage}";
        }

        return RedirectToAction(nameof(Index));
    }

    //
    // GET: /Admin/Memory/DownloadDump?fileName=...
    public ActionResult DownloadDump(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return BadRequest("File name is required");
        }

        // Security: Only allow downloading from the known dump directory
        var dumpDir = GcDiagnostics.DefaultDumpDirectory;
        var filePath = Path.Combine(dumpDir, Path.GetFileName(fileName));

        if (!System.IO.File.Exists(filePath))
        {
            return NotFound($"Dump file not found: {fileName}");
        }

        Logger.LogInformation("Downloading dump file: {FilePath}", filePath);
        return PhysicalFile(filePath, "application/octet-stream", Path.GetFileName(filePath));
    }

    //
    // POST: /Admin/Memory/DeleteDump
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult DeleteDump(string fileName)
    {
        if (GcDiagnostics.DeleteDump(fileName))
        {
            Logger.LogInformation("Deleted dump file: {FileName}", fileName);
            TempData["Message"] = $"Deleted dump file: {fileName}";
        }
        else
        {
            Logger.LogWarning("Failed to delete dump file: {FileName}", fileName);
            TempData["ErrorMessage"] = $"Failed to delete dump file: {fileName}";
        }

        return RedirectToAction(nameof(Index));
    }

    //
    // POST: /Admin/Memory/DeleteAllDumps
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult DeleteAllDumps()
    {
        var count = GcDiagnostics.DeleteAllDumps();
        Logger.LogInformation("Deleted {Count} dump files", count);
        TempData["Message"] = $"Deleted {count} dump file(s).";
        return RedirectToAction(nameof(Index));
    }
}
