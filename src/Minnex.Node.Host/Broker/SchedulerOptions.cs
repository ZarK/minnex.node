using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Host.Broker;

/// <summary>
/// The numbers of the scheduler (scheduler note, section 3). The defaults are the note's; <c>scheduler</c> in
/// settings.json changes them, in seconds and counts, for example <c>{ "coldStartGatherSeconds": 3 }</c>.
/// </summary>
public sealed record SchedulerOptions
{
    /// <summary>Recent service halves in this time (3.3).</summary>
    public TimeSpan ServiceHalfLife { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>A model that is not loaded starts at the latest when its oldest item has waited this long (3.4, cold start).</summary>
    public TimeSpan ColdStartGatherMax { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>A loaded model gives way to another that has waited max(this, <see cref="CampaignLoadFactor"/> x its load time) (3.4).</summary>
    public TimeSpan CampaignMinWait { get; init; } = TimeSpan.FromMinutes(10);

    public double CampaignLoadFactor { get; init; } = 10;

    /// <summary>After an interactive call that swapped models, the swap group stays on that model this long (3.4).</summary>
    public TimeSpan InteractiveStay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Items in one native background batch.</summary>
    public int BatchMaxItems { get; init; } = 64;

    /// <summary>Items of one interactive request; a larger one runs in the background lane (3.2).</summary>
    public int InteractiveMaxItems { get; init; } = 100;

    /// <summary>The scheduler forgets a loaded native model after this time without calls (3.5).</summary>
    public TimeSpan ModelIdleUnload { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Idle work runs only after this time without input on the machine (3.2).</summary>
    public TimeSpan MachineIdleAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The load time and the warm time of one item that the scheduler assumes before it has measured them.</summary>
    public TimeSpan DefaultLoad { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan DefaultItem { get; init; } = TimeSpan.FromMilliseconds(30);

    /// <summary>Model memory that one graphics adapter holds at once, when Node cannot read the adapter's memory.</summary>
    public long GpuModelBytes { get; init; } = 8L << 30;

    /// <summary>Model memory that the CPU holds at once.</summary>
    public long CpuModelBytes { get; init; } = 8L << 30;

    /// <summary>A call to a backend fails its item after this many tries (3.5).</summary>
    public int EndpointTries { get; init; } = 3;

    public static SchedulerOptions From(JsonObject? json)
    {
        var options = new SchedulerOptions();
        if (json is null) return options;
        TimeSpan Seconds(string name, TimeSpan fallback) =>
            json[name] is { } node && node.GetValueKind() == JsonValueKind.Number && double.Parse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) is var value && value >= 0
                ? TimeSpan.FromSeconds(value)
                : fallback;
        int Count(string name, int fallback) =>
            json[name] is { } node && node.GetValueKind() == JsonValueKind.Number && int.TryParse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : fallback;
        long Bytes(string name, long fallback) =>
            json[name] is { } node && node.GetValueKind() == JsonValueKind.Number && long.TryParse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : fallback;
        return options with
        {
            ServiceHalfLife = Seconds("serviceHalfLifeSeconds", options.ServiceHalfLife),
            ColdStartGatherMax = Seconds("coldStartGatherSeconds", options.ColdStartGatherMax),
            CampaignMinWait = Seconds("campaignMinWaitSeconds", options.CampaignMinWait),
            InteractiveStay = Seconds("interactiveStaySeconds", options.InteractiveStay),
            BatchMaxItems = Count("batchMaxItems", options.BatchMaxItems),
            InteractiveMaxItems = Count("interactiveMaxItems", options.InteractiveMaxItems),
            ModelIdleUnload = Seconds("modelIdleUnloadSeconds", options.ModelIdleUnload),
            MachineIdleAfter = Seconds("machineIdleSeconds", options.MachineIdleAfter),
            DefaultLoad = Seconds("defaultLoadSeconds", options.DefaultLoad),
            DefaultItem = Seconds("defaultItemSeconds", options.DefaultItem),
            GpuModelBytes = Bytes("gpuModelBytes", options.GpuModelBytes),
            CpuModelBytes = Bytes("cpuModelBytes", options.CpuModelBytes),
            EndpointTries = Count("endpointTries", options.EndpointTries),
        };
    }
}
