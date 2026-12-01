using System.Runtime.InteropServices;

namespace EcProbe
{
    /// <summary>Minimal access to the ASUS ATK ACPI interface, framed the same way as G-Helper's AsusACPI.</summary>
    sealed class AtkAcpi : IDisposable
    {
        const uint ControlCode = 0x0022240C;
        const uint DSTS = 0x53545344;
        const uint DEVS = 0x53564544;

        public const uint CpuFan = 0x00110013;
        public const uint GpuFan = 0x00110014;
        public const uint TempCpu = 0x00120094;
        public const uint TempGpu = 0x00120097;
        public const uint PerformanceMode = 0x00120075;
        public const uint CpuFanCurve = 0x00110024;
        public const uint GpuFanCurve = 0x00110025;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr dev, uint code, byte[] inB, uint inSz, byte[] outB, uint outSz, ref uint ret, IntPtr ovl);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        readonly IntPtr _handle;

        public bool IsOpen => _handle != IntPtr.Zero && _handle != new IntPtr(-1);

        public AtkAcpi()
        {
            _handle = CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        }

        int? Call(uint method, byte[] args)
        {
            var buf = new byte[8 + args.Length];
            BitConverter.GetBytes(method).CopyTo(buf, 0);
            BitConverter.GetBytes((uint)args.Length).CopyTo(buf, 4);
            args.CopyTo(buf, 8);
            var outBuf = new byte[16];
            uint ret = 0;
            if (!DeviceIoControl(_handle, ControlCode, buf, (uint)buf.Length, outBuf, (uint)outBuf.Length, ref ret, IntPtr.Zero)) return null;
            return BitConverter.ToInt32(outBuf, 0);
        }

        /// <summary>Same as G-Helper's AsusACPI.DeviceGet: DSTS result minus 0x10000.</summary>
        public int DeviceGet(uint deviceId)
        {
            var args = new byte[8];
            BitConverter.GetBytes(deviceId).CopyTo(args, 0);
            var r = Call(DSTS, args);
            return r is null ? int.MinValue : r.Value - 65536;
        }

        /// <summary>Same as G-Helper's AsusACPI.DeviceSet(id, int). Returns 1 on success.</summary>
        public int DeviceSet(uint deviceId, int value)
        {
            var args = new byte[8];
            BitConverter.GetBytes(deviceId).CopyTo(args, 0);
            BitConverter.GetBytes((uint)value).CopyTo(args, 4);
            return Call(DEVS, args) ?? int.MinValue;
        }

        /// <summary>Same as G-Helper's AsusACPI.DeviceSet(id, byte[]). Returns 1 on success.</summary>
        public int DeviceSet(uint deviceId, byte[] parameters)
        {
            var args = new byte[4 + parameters.Length];
            BitConverter.GetBytes(deviceId).CopyTo(args, 0);
            parameters.CopyTo(args, 4);
            return Call(DEVS, args) ?? int.MinValue;
        }

        /// <summary>Fan speed the way G-Helper shows it: low 16 bits in units of 100 RPM.</summary>
        public int FanRpm(uint endpoint)
        {
            int raw = DeviceGet(endpoint);
            if (raw == int.MinValue) return -1;
            int fan = raw & 0xFFFF;
            return (fan > 120 || (fan == 0 && raw < 0)) ? -1 : fan * 100;
        }

        public void Dispose()
        {
            if (IsOpen) CloseHandle(_handle);
        }
    }
}
