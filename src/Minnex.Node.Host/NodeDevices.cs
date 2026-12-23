using System.Runtime.InteropServices;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host;

/// <summary>
/// The devices of this machine that Minnex Node can run models on: the CPU, and the graphics adapter that the runtime
/// chooses (WebGPU, or Core ML when MINNEX_MODEL_DEVICE asks for it on macOS). Discovered once, on first use, because
/// the discovery loads ONNX Runtime and the WebGPU plugin.
/// </summary>
public static class NodeDevices
{
    static readonly Lazy<IReadOnlyList<NodeDevice>> Discovered = new(Discover);

    public static IReadOnlyList<NodeDevice> Current => Discovered.Value;

    public static NodeDevice Cpu { get; } = new("cpu", "cpu", $"{RuntimeInformation.ProcessArchitecture} CPU, {Environment.ProcessorCount} threads", "cpu");

    static IReadOnlyList<NodeDevice> Discover()
    {
        ModelDeviceChoice choice;
        try
        {
            choice = ModelDevices.Choose(Environment.GetEnvironmentVariable(ModelDevices.EnvironmentName));
        }
        catch (ArgumentException)
        {
            return [Cpu];
        }

        return choice.Device.IsGpu
            ? [Cpu, new NodeDevice("gpu:0", "gpu", choice.Device.Name, choice.Device.Key)]
            : [Cpu];
    }
}
