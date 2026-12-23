using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Minnex.Node.Runtime;
using NetVips;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// A long run of the graphics models as a photo import runs them, at full speed: the SigLIP 2 image embedding, the
/// sensitivity check, faces and text reading, from several callers at once, over public photos scaled to the large tier
/// (1,024 pixels on the long side) as the Photos thumbnail stage stores it. Every few minutes the process's graphics device
/// is removed as an adapter reset removes it (<see cref="GpuDeviceRemoval"/>). Each minute a line with the work done, the
/// slowest run of each kind, the process memory and the graphics memory goes to the output and to a CSV file. No call
/// may fail. A measurement: it needs <c>MINNEX_RUNTIME_SOAK_MINUTES</c>, <c>MINNEX_PACKS_DIR</c> with the packs and
/// <c>MINNEX_SOAK_PHOTOS</c>, a folder of JPEG photos; <c>MINNEX_SOAK_LOSS_MINUTES</c> (default 15, 0 for none) sets how
/// often the device is removed, and <c>MINNEX_SOAK_CSV</c> where the CSV goes.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class WebGpuSoak(ITestOutputHelper output)
{
    private static readonly ModelWorkPriority Import = ModelWorkPriority.Background("soak", 30);
    private static readonly string[] Kinds = { "image", "sensitivity", "faces", "text" };

    private sealed record Picture(RgbPixels Rgb, FacePicture Face, BgrPixels Bgr);

    [Fact]
    public async Task ModelsRunForHoursWithDeviceLossesAndNoFailure()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MINNEX_RUNTIME_SOAK_MINUTES"), out var minutes) || minutes <= 0
            || Environment.GetEnvironmentVariable("MINNEX_SOAK_PHOTOS") is not { Length: > 0 } photos
            || ModelTestSupport.LocalModels() is not { } registry)
        {
            output.WriteLine("A measurement: set MINNEX_RUNTIME_SOAK_MINUTES, MINNEX_PACKS_DIR and MINNEX_SOAK_PHOTOS to run it.");
            return;
        }

        var lossMinutes = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_SOAK_LOSS_MINUTES"), out var every) ? every : 15;
        var csvPath = Environment.GetEnvironmentVariable("MINNEX_SOAK_CSV") ?? Path.Combine(Path.GetTempPath(), "minnex-webgpu-soak.csv");
        var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? "auto" : Environment.GetEnvironmentVariable(name));
        using var runtime = new ModelRuntime(options, registry);
        Require(runtime.DeviceChoice.Device.Kind == ModelDeviceKind.WebGpu, $"The soak runs on the graphics adapter; the runtime chose {runtime.DeviceChoice.Device.Name} ({runtime.DeviceChoice.Note}).");
        var adapter = runtime.DeviceChoice.Device.Adapter!;

        var files = Directory.EnumerateFiles(photos, "*.jpg", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Take(256).ToArray();
        Require(files.Length >= 32, "The soak needs at least 32 photos.");
        var pictures = new Picture[files.Length];
        Parallel.For(0, files.Length, index => pictures[index] = LargeTier(files[index]));
        output.WriteLine($"{pictures.Length} photos at the large tier, on {adapter.Name}, for {minutes} minutes, the device removed every {lossMinutes} minutes.");

        var images = new SiglipImageEncoder(runtime, SiglipModel.Load(registry.Verify(ModelCatalog.SiglipBaseId)));
        var sensitivity = SensitivityDetector.Load(runtime, registry.Verify(ModelCatalog.SensitivityDetectorId));
        using var text = new PpOcrTextReader(runtime, TextReadingModels.Load(registry), Import);
        var faces = FaceLaneAnalyzer.Open(runtime, Import, CancellationToken.None);

        var done = new long[Kinds.Length];
        var slowest = new long[Kinds.Length];
        var failures = new ConcurrentQueue<string>();
        var end = DateTime.UtcNow.AddMinutes(minutes);
        var watch = Stopwatch.StartNew();

        void Timed(int kind, Action action)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failures.Enqueue($"{watch.Elapsed:hh\\:mm\\:ss} {Kinds[kind]}: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            var elapsed = Stopwatch.GetTimestamp() - started;
            Interlocked.Increment(ref done[kind]);
            long seen;
            while (elapsed > (seen = Interlocked.Read(ref slowest[kind])) && Interlocked.CompareExchange(ref slowest[kind], elapsed, seen) != seen)
            {
            }
        }

        // Four callers, as the import runs its graphics stages side by side: images and the sensitivity check in batches,
        // faces and text one photo at a time.
        var callers = new[]
        {
            Task.Factory.StartNew(() => Loop(index => Timed(0, () => images.EmbedAsync(Batch(pictures, index, 32).Select(picture => images.Prepare(picture.Rgb)).ToArray(), Import).GetAwaiter().GetResult())), TaskCreationOptions.LongRunning),
            Task.Factory.StartNew(() => Loop(index => Timed(1, () => sensitivity.ReadAsync(Batch(pictures, index, 32).Select(picture => sensitivity.Prepare(picture.Rgb)).ToArray(), Import).GetAwaiter().GetResult())), TaskCreationOptions.LongRunning),
            Task.Factory.StartNew(() => Loop(index => Timed(2, () => faces.Analyze(pictures[index % pictures.Length].Face, 1, CancellationToken.None))), TaskCreationOptions.LongRunning),
            Task.Factory.StartNew(() => Loop(index => Timed(3, () => text.Recognize(pictures[index % pictures.Length].Bgr, CancellationToken.None))), TaskCreationOptions.LongRunning),
        };

        void Loop(Action<int> step)
        {
            for (var index = 0; DateTime.UtcNow < end; index++)
            {
                step(index);
            }
        }

        using var csv = new StreamWriter(csvPath, append: false) { AutoFlush = true };
        csv.WriteLine("minute,images,sensitivity,faces,text,slowest_image_ms,slowest_sensitivity_ms,slowest_faces_ms,slowest_text_ms,failures,device_losses,plugin_restarts,open_sessions,process_private_mb,gpu_process_dedicated_mb,gpu_used_mb,longest_gpu_run_ms,longest_gpu_model");
        var nextLoss = lossMinutes > 0 ? TimeSpan.FromMinutes(lossMinutes) : TimeSpan.MaxValue;
        var removals = 0;
        var all = Task.WhenAll(callers);
        for (var minute = 1; await Task.WhenAny(all, Task.Delay(TimeSpan.FromMinutes(1))) != all; minute++)
        {
            if (watch.Elapsed >= nextLoss && DateTime.UtcNow < end.AddMinutes(-1))
            {
                GpuDeviceRemoval.Remove(adapter.VendorId);
                removals++;
                nextLoss += TimeSpan.FromMinutes(lossMinutes);
            }

            var lane = runtime.Status().Lanes.Single(item => item.Device == runtime.DeviceChoice.Device.Key);
            var slow = Enumerable.Range(0, Kinds.Length)
                    .Select(kind => (Interlocked.Exchange(ref slowest[kind], 0) * 1000.0 / Stopwatch.Frequency).ToString("F0", CultureInfo.InvariantCulture))
                    .ToArray();
            var line = string.Join(',', new[]
            {
                minute.ToString(CultureInfo.InvariantCulture),
                done[0].ToString(CultureInfo.InvariantCulture), done[1].ToString(CultureInfo.InvariantCulture),
                done[2].ToString(CultureInfo.InvariantCulture), done[3].ToString(CultureInfo.InvariantCulture),
            }.Concat(slow).Concat(new[]
            {
                failures.Count.ToString(CultureInfo.InvariantCulture),
                lane.DeviceLosses.ToString(CultureInfo.InvariantCulture),
                WebGpuProvider.Restarts.ToString(CultureInfo.InvariantCulture),
                ModelSessions.OpenWebGpuSessions.ToString(CultureInfo.InvariantCulture),
                (Process.GetCurrentProcess().PrivateMemorySize64 / 1048576).ToString(CultureInfo.InvariantCulture),
                GpuProcessDedicatedMegabytes(),
                GpuUsedMegabytes(),
                (Longest(lane)?.LongestRunMilliseconds ?? 0).ToString("F0", CultureInfo.InvariantCulture),
                Path.GetFileName(Longest(lane)?.ModelPath ?? ""),
            }));
            csv.WriteLine(line);
            output.WriteLine(line);
        }

        var status = runtime.Status();
        foreach (var model in status.Lanes.Single(item => item.Device == runtime.DeviceChoice.Device.Key).Runs ?? Array.Empty<ModelRunTotals>())
        {
            output.WriteLine($"{Path.GetFileName(Path.GetDirectoryName(model.ModelPath))}/{Path.GetFileName(model.ModelPath)}: {model.Runs} runs, {model.RunMilliseconds / Math.Max(1, model.Runs):F1} ms a run, the longest {model.LongestRunMilliseconds:F0} ms.");
        }

        output.WriteLine($"{removals} device removals; {WebGpuProvider.Restarts} plugin restarts; on the CPU: {string.Join("; ", status.CpuFallbacks.Keys.Select(Path.GetFileName))}");
        foreach (var failure in failures.Take(20))
        {
            output.WriteLine(failure);
        }

        Require(failures.IsEmpty, $"{failures.Count} calls failed; the first: {failures.FirstOrDefault()}");
        Require(status.CpuFallbacks.Count == 0 && status.GpuLost is null, "Every model ends on the graphics adapter.");
    }

    private static ModelRunTotals? Longest(ModelLaneStatus lane) => lane.Runs?.MaxBy(model => model.LongestRunMilliseconds);

    private static IEnumerable<Picture> Batch(Picture[] pictures, int index, int size) =>
            Enumerable.Range(index * size, size).Select(at => pictures[at % pictures.Length]);

    /// <summary>The large tier as the Photos thumbnail stage stores it: 1,024 px on the long side, JPEG quality 88, decoded.</summary>
    private static Picture LargeTier(string path)
    {
        using var original = Image.NewFromFile(path);
        using var upright = original.Autorot();
        var scale = 1024 / (double)Math.Max(upright.Width, upright.Height);
        using var resized = upright.Resize(scale, kernel: Enums.Kernel.Lanczos3);
        var jpeg = resized.JpegsaveBuffer(q: 88, interlace: false, keep: Enums.ForeignKeep.None);
        var file = Path.Combine(Path.GetTempPath(), "minnex-soak-" + Guid.NewGuid().ToString("N") + ".jpg");
        File.WriteAllBytes(file, jpeg);
        try
        {
            return new Picture(ModelReferenceTests.Decode(file), FaceReferenceTests.Load(file), TextReadingReferenceTests.ReadBgr(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>This process's dedicated graphics memory, from the Windows performance counters, in MB.</summary>
    private static string GpuProcessDedicatedMegabytes()
    {
        var pid = Environment.ProcessId;
        var value = Command("powershell", $"-NoProfile -Command \"((Get-Counter '\\GPU Process Memory(pid_{pid}_*)\\Dedicated Usage' -ErrorAction SilentlyContinue).CounterSamples | Measure-Object CookedValue -Sum).Sum\"");
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bytes) ? (bytes / 1048576).ToString("F0", CultureInfo.InvariantCulture) : "";
    }

    private static string GpuUsedMegabytes() => Command("nvidia-smi", "--query-gpu=memory.used --format=csv,noheader,nounits").Split('\n')[0].Trim();

    private static string Command(string file, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit(30_000);
            return text.Trim();
        }
        catch (Exception)
        {
            return "";
        }
    }
}
