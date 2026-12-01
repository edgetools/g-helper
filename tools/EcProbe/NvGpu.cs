using NvAPIWrapper;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.GPU;

namespace EcProbe
{
    /// <summary>NVIDIA core temperature the way G-Helper reads it: only queried while the driver reports the GPU powered.</summary>
    sealed class NvGpu
    {
        readonly PhysicalGPU? _gpu;

        public string Name => _gpu?.FullName ?? "none";

        public NvGpu()
        {
            try
            {
                NVIDIA.Initialize();
                _gpu = PhysicalGPU.GetPhysicalGPUs().FirstOrDefault();
            }
            catch { _gpu = null; }
        }

        /// <summary>"active", "asleep" (powered down, not woken) or "off" (not present / driver unavailable).</summary>
        public string State()
        {
            if (_gpu is null) return "off";
            try { GPUApi.GetCurrentPerformanceState(_gpu.Handle); return "active"; }
            catch (Exception ex) { return ex.Message == "NVAPI_GPU_NOT_POWERED" ? "asleep" : "off"; }
        }

        public int? Temperature()
        {
            if (_gpu is null) return null;
            try
            {
                var sensors = GPUApi.GetThermalSettings(_gpu.Handle).Sensors;
                return sensors?.FirstOrDefault(s => s.Target == ThermalSettingsTarget.GPU)?.CurrentTemperature;
            }
            catch { return null; }
        }
    }
}
