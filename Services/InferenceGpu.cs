using System.Runtime.InteropServices;

namespace Gallery.Services;

/// <summary>按 Windows 高性能偏好选卡，并映射回 DirectML 使用的 DXGI 普通枚举序号。</summary>
internal static class InferenceGpu
{
    internal sealed record Device(int Index, string Name);

    internal static Device Select()
    {
        var factoryId = new Guid("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref factoryId, out var factory));
        try
        {
            var adapterId = new Guid("29038f61-3839-4626-91fd-086879011a05");
            var preferred = Method<EnumPreferred>(factory, 29);
            Marshal.ThrowExceptionForHR(preferred(factory, 0, 2, ref adapterId, out var adapter));
            Description wanted;
            try { Marshal.ThrowExceptionForHR(Method<GetDescription>(adapter, 10)(adapter, out wanted)); }
            finally { Marshal.Release(adapter); }

            var enumerate = Method<EnumAdapter>(factory, 12);
            for (uint index = 0; ; index++)
            {
                var result = enumerate(factory, index, out adapter);
                if (result == unchecked((int)0x887A0002)) break;
                Marshal.ThrowExceptionForHR(result);
                try
                {
                    Marshal.ThrowExceptionForHR(Method<GetDescription>(adapter, 10)(adapter, out var description));
                    if (description.Luid == wanted.Luid) return new((int)index, description.Name);
                }
                finally { Marshal.Release(adapter); }
            }
            throw new InvalidOperationException("无法定位 Windows 高性能 GPU 的 DirectML 设备序号");
        }
        finally { Marshal.Release(factory); }
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate
        => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumPreferred(IntPtr self, uint index, uint preference, ref Guid iid, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapter(IntPtr self, uint index, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescription(IntPtr self, out Description description);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Description
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
        public uint VendorId, DeviceId, SubSystemId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long Luid;
        public uint Flags;
    }
}
