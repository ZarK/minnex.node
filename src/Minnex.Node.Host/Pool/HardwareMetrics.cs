using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Minnex.Node.Host.Network;
using Microsoft.Win32;

namespace Minnex.Node.Host.Pool;

/// <summary>Snapshot of the local host's hardware identity and accelerator capabilities.</summary>
public sealed record HardwareSnapshot(
    string OperatingSystem,
    string CpuModel,
    int CpuCores,
    string? GpuModel,
    long? GpuVramBytes,
    long? SystemMemoryBytes = null);

/// <summary>Full status view for one Node (local or paired peer) reported by /v1/status and /v1/queue.</summary>
public sealed record NodeHardwareStatusView(
    string NodeId,
    string ComputerName,
    IReadOnlyList<string> IpAddresses,
    string OperatingSystem,
    string CpuModel,
    int CpuCores,
    string? GpuModel,
    long? GpuVramBytes,
    string State,
    string? ActiveStage,
    string? WarmModel,
    double ItemsPerSecond,
    int InFlightItems,
    long CompletedItems,
    long? SystemMemoryBytes = null);

/// <summary>Probes CPU, GPU, and system memory hardware identity for reporting in /v1/status and /v1/queue.</summary>
public interface IHardwareProbe
{
    HardwareSnapshot Probe(IReadOnlyList<NodeDevice> devices);
}

/// <summary>
/// Cross-platform hardware probe using runtime device discovery, managed OS info, and bounded subprocesses
/// (never blocking indefinitely and never touching user profile files).
/// </summary>
public sealed partial class DefaultHardwareProbe : IHardwareProbe
{
    readonly Lazy<string> _cpuModel = new(ReadCpuModel);
    readonly Lazy<int> _cpuCores = new(ReadCpuCores);
    readonly Lazy<long?> _systemMemoryBytes = new(ReadSystemMemoryBytes);
    readonly Lazy<(string? Model, long? VramBytes)> _osGpu;

    public DefaultHardwareProbe()
    {
        _osGpu = new(() => ReadOsGpu(_cpuModel.Value, _systemMemoryBytes.Value));
    }

    public HardwareSnapshot Probe(IReadOnlyList<NodeDevice> devices)
    {
        var os = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux";

        var runtimeGpu = devices.FirstOrDefault(d => string.Equals(d.Kind, "gpu", StringComparison.OrdinalIgnoreCase));
        var gpuModel = runtimeGpu?.Name;
        var gpuVram = runtimeGpu?.MemoryBytes;

        if (string.IsNullOrWhiteSpace(gpuModel) || IsPlaceholderGpuName(gpuModel))
        {
            var osGpu = _osGpu.Value;
            if (!string.IsNullOrWhiteSpace(osGpu.Model))
            {
                gpuModel = osGpu.Model;
                gpuVram ??= osGpu.VramBytes;
            }
            else if (IsPlaceholderGpuName(gpuModel))
            {
                gpuModel = null;
            }
        }

        if (gpuVram is null or <= 0)
            gpuVram = _osGpu.Value.VramBytes;

        return new HardwareSnapshot(
            os,
            _cpuModel.Value,
            _cpuCores.Value,
            gpuModel,
            gpuVram,
            _systemMemoryBytes.Value);
    }

    public static bool IsPlaceholderGpuName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var trimmed = name.Trim();
        if (trimmed.Equals("Unknown GPU", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("GPU", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return PlaceholderGpuPattern().IsMatch(trimmed);
    }

    public static string CleanCpuBrand(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return WhitespaceRunPattern().Replace(raw.Trim(), " ");
    }

    public static long? ParseMacOsMemSize(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        return long.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) && bytes > 0
            ? bytes
            : null;
    }

    public static long? ParseLinuxMemInfo(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line["MemTotal:".Length..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 1 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb) && kb > 0)
                return kb * 1024L;
        }
        return null;
    }

    public static (string? Model, long? VramBytes) ParseMacOsDisplaysJson(string? json, string? cpuModel = null, long? systemMemoryBytes = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("SPDisplaysDataType", out var displays) || displays.ValueKind != JsonValueKind.Array)
                return (null, null);

            foreach (var item in displays.EnumerateArray())
            {
                string? model = null;
                if (item.TryGetProperty("spdisplays_renderer", out var renderer) && renderer.ValueKind == JsonValueKind.String)
                    model = renderer.GetString()?.Trim();
                else if (item.TryGetProperty("sppci_model", out var pciModel) && pciModel.ValueKind == JsonValueKind.String)
                    model = pciModel.GetString()?.Trim();

                if (string.IsNullOrWhiteSpace(model) || IsPlaceholderGpuName(model)) continue;

                string? cores = null;
                if (item.TryGetProperty("spdisplays_cores", out var coresEl))
                {
                    cores = coresEl.ValueKind switch
                    {
                        JsonValueKind.Number => coresEl.GetInt32().ToString(CultureInfo.InvariantCulture),
                        JsonValueKind.String => coresEl.GetString()?.Trim(),
                        _ => null,
                    };
                }

                long? vram = null;
                if (item.TryGetProperty("spdisplays_vram", out var vramEl) && vramEl.ValueKind == JsonValueKind.String)
                    vram = ParseMemorySizeString(vramEl.GetString());

                var isAppleSilicon = model.StartsWith("Apple ", StringComparison.OrdinalIgnoreCase);
                if (isAppleSilicon && !string.IsNullOrWhiteSpace(cores) && int.TryParse(cores, out var coreCount) && coreCount > 0)
                {
                    model = $"{model} ({coreCount}-core GPU, unified memory)";
                    vram ??= systemMemoryBytes;
                }
                else if (isAppleSilicon && vram is null && systemMemoryBytes is not null)
                {
                    model = $"{model} (unified memory)";
                    vram = systemMemoryBytes;
                }

                return (model, vram);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    public static (string? Model, long? VramBytes) ParseNvidiaSmiCsv(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return (null, null);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var comma = line.LastIndexOf(',');
            if (comma < 0)
            {
                if (!IsPlaceholderGpuName(line)) return (line, null);
                continue;
            }

            var name = line[..comma].Trim();
            var memText = line[(comma + 1)..].Trim();
            if (IsPlaceholderGpuName(name)) continue;

            long? vramBytes = null;
            if (long.TryParse(memText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mib) && mib > 0)
                vramBytes = mib * 1024L * 1024L;
            else
                vramBytes = ParseMemorySizeString(memText);

            return (name, vramBytes);
        }
        return (null, null);
    }

    public static string? ParseLspciGpuLine(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (!line.Contains("VGA compatible controller", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("3D controller", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Display controller", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Format: "01:00.0 VGA compatible controller: NVIDIA Corporation AD102 [GeForce RTX 4090] (rev a1)"
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            var rest = colon >= 0 ? line[(colon + 2)..].Trim() : line;
            var bracketMatch = LspciBracketPattern().Match(rest);
            if (bracketMatch.Success)
            {
                var vendor = rest.Split(' ')[0];
                var inner = bracketMatch.Groups[1].Value.Trim();
                if (!IsPlaceholderGpuName(inner))
                    return inner.Contains(vendor, StringComparison.OrdinalIgnoreCase) ? inner : $"{vendor} {inner}";
            }

            // Strip trailing "(rev XX)"
            var cleaned = RevSuffixPattern().Replace(rest, "").Trim();
            if (!IsPlaceholderGpuName(cleaned)) return cleaned;
        }
        return null;
    }

    static long? ParseMemorySizeString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = MemorySizePattern().Match(text);
        if (!match.Success) return null;
        if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || num <= 0)
            return null;
        var unit = match.Groups[2].Value.ToUpperInvariant();
        return unit switch
        {
            "TB" => (long)(num * 1024d * 1024d * 1024d * 1024d),
            "GB" => (long)(num * 1024d * 1024d * 1024d),
            "MB" => (long)(num * 1024d * 1024d),
            "KB" => (long)(num * 1024d),
            _ => null,
        };
    }

    static int ReadCpuCores()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (BoundedProcess.TryRun("sysctl", ["-n", "hw.ncpu"], TimeSpan.FromMilliseconds(1000), out var output)
                && int.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ncpu)
                && ncpu > 0)
            {
                return ncpu;
            }
        }
        return Math.Max(1, Environment.ProcessorCount);
    }

    static long? ReadSystemMemoryBytes()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (BoundedProcess.TryRun("sysctl", ["-n", "hw.memsize"], TimeSpan.FromMilliseconds(1000), out var output))
            {
                var parsed = ParseMacOsMemSize(output);
                if (parsed is not null) return parsed;
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                if (File.Exists("/proc/meminfo"))
                {
                    var parsed = ParseLinuxMemInfo(File.ReadAllText("/proc/meminfo"));
                    if (parsed is not null) return parsed;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var gcTotal = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return gcTotal > 0 ? gcTotal : null;
    }

    static string ReadCpuModel()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (File.Exists("/proc/cpuinfo"))
                {
                    foreach (var line in File.ReadLines("/proc/cpuinfo"))
                    {
                        if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase)
                            || line.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase))
                        {
                            var colon = line.IndexOf(':');
                            if (colon >= 0)
                            {
                                var value = CleanCpuBrand(line[(colon + 1)..]);
                                if (value.Length > 0) return value;
                            }
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (BoundedProcess.TryRun("sysctl", ["-n", "machdep.cpu.brand_string"], TimeSpan.FromMilliseconds(1000), out var output))
            {
                var trimmed = CleanCpuBrand(output);
                if (trimmed.Length > 0) return trimmed;
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                var name = key?.GetValue("ProcessorNameString") as string;
                var cleaned = CleanCpuBrand(name);
                if (cleaned.Length > 0) return cleaned;
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }

            var id = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
            if (!string.IsNullOrWhiteSpace(id)) return CleanCpuBrand(id);
        }

        return $"{RuntimeInformation.ProcessArchitecture} CPU ({Math.Max(1, Environment.ProcessorCount)} cores)";
    }

    static (string? Model, long? VramBytes) ReadOsGpu(string cpuModel, long? systemMemoryBytes)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (BoundedProcess.TryRun("system_profiler", ["SPDisplaysDataType", "-json"], TimeSpan.FromSeconds(3), out var json))
            {
                var parsed = ParseMacOsDisplaysJson(json, cpuModel, systemMemoryBytes);
                if (parsed.Model is not null) return parsed;
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            if (BoundedProcess.TryRun("nvidia-smi", ["--query-gpu=name,memory.total", "--format=csv,noheader,nounits"], TimeSpan.FromSeconds(2), out var nvidia))
            {
                var parsed = ParseNvidiaSmiCsv(nvidia);
                if (parsed.Model is not null) return parsed;
            }
            if (BoundedProcess.TryRun("lspci", [], TimeSpan.FromSeconds(2), out var lspci))
            {
                var name = ParseLspciGpuLine(lspci);
                if (name is not null) return (name, null);
            }
        }
        return (null, null);
    }

    [GeneratedRegex(@"^(?:Apple\s+|NVIDIA\s+|AMD\s+|Intel\s+)?graphics\s+[0-9a-f]{4}$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderGpuPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRunPattern();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex LspciBracketPattern();

    [GeneratedRegex(@"\s*\(rev\s+[0-9a-f]+\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex RevSuffixPattern();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(TB|GB|MB|KB)", RegexOptions.IgnoreCase)]
    private static partial Regex MemorySizePattern();
}
