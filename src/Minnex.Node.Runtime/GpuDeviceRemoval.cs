using System.Runtime.InteropServices;

namespace Minnex.Node.Runtime;

/// <summary>
/// Removes this process's Direct3D 12 device on a graphics adapter, as Windows does to every device of a process when the
/// adapter is reset after a GPU timeout (TDR). A Direct3D 12 device is one object per adapter and process, so the device
/// made here is the device the WebGPU plugin (Dawn) runs on, and <c>ID3D12Device5::RemoveDevice</c> loses it the way a
/// reset does. Other processes and the adapter itself are not touched. Windows only. The tests use it, and debug builds
/// through <see cref="DebugDeviceLoss"/>.
/// </summary>
internal static class GpuDeviceRemoval
{
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const int FeatureLevel11 = 0xb000;
    private const uint MostAdapters = 64;

    private static readonly Guid FactoryId = new("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
    private static readonly Guid Device5Id = new("8b4f173b-2fea-4b80-8f58-4307191ab95d"); // ID3D12Device5

    // IDXGIFactory1::EnumAdapters1, IDXGIAdapter1::GetDesc1, ID3D12Device::GetDeviceRemovedReason,
    // ID3D12Device5::RemoveDevice: places in their vtables.
    private const int EnumAdapters1 = 12;
    private const int GetDesc1 = 10;
    private const int GetDeviceRemovedReason = 37;
    private const int RemoveDeviceSlot = 58;

    /// <summary>
    /// Loses the device of this process on the first adapter of <paramref name="vendorId"/> (NVIDIA by default). Returns the
    /// reason Direct3D gives after the removal (DXGI_ERROR_DEVICE_REMOVED, 0x887A0005), or throws when there is no such adapter.
    /// </summary>
    public static int Remove(uint vendorId = 0x10DE)
    {
        var adapter = FindAdapter(vendorId);
        try
        {
            var device5 = Device5Id;
            Check(D3D12CreateDevice(adapter, FeatureLevel11, ref device5, out var device), "D3D12CreateDevice");
            try
            {
                Call<RemoveDeviceFn>(device, RemoveDeviceSlot)(device);
                return Call<GetReasonFn>(device, GetDeviceRemovedReason)(device);
            }
            finally
            {
                Marshal.Release(device);
            }
        }
        finally
        {
            Marshal.Release(adapter);
        }
    }

    private static IntPtr FindAdapter(uint vendorId)
    {
        var factoryId = FactoryId;
        Check(CreateDXGIFactory1(ref factoryId, out var factory), "CreateDXGIFactory1");
        try
        {
            // A computer has a few adapters; the list is read no further than this many.
            for (uint index = 0; index < MostAdapters; index++)
            {
                var result = Call<EnumAdaptersFn>(factory, EnumAdapters1)(factory, index, out var adapter);
                if (result == DxgiErrorNotFound)
                {
                    break;
                }

                Check(result, "EnumAdapters1");
                var description = new byte[512];
                Check(Call<GetDescFn>(adapter, GetDesc1)(adapter, description), "GetDesc1");
                if (BitConverter.ToUInt32(description, 256) == vendorId)
                {
                    return adapter;
                }

                Marshal.Release(adapter);
            }

            throw new InvalidOperationException($"No graphics adapter of vendor {vendorId:X4}.");
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    private static T Call<T>(IntPtr instance, int slot)
            where T : Delegate
    {
        var table = Marshal.ReadIntPtr(instance);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, slot * IntPtr.Size));
    }

    private static void Check(int result, string call)
    {
        if (result < 0)
        {
            throw new InvalidOperationException($"{call} failed: 0x{result:X8}.");
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdaptersFn(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescFn(IntPtr adapter, byte[] description);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RemoveDeviceFn(IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetReasonFn(IntPtr device);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);

    [DllImport("d3d12.dll")]
    private static extern int D3D12CreateDevice(IntPtr adapter, int minimumFeatureLevel, ref Guid id, out IntPtr device);
}
