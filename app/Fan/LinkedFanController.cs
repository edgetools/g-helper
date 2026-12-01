namespace GHelper.Fan
{
    /// <summary>
    /// Pure control law for direct fan control (no I/O, no G-Helper dependencies).
    ///
    /// Each fan curve is evaluated against its own sensor (CPU curve with CPU temp, GPU curve with GPU temp),
    /// and both fans run at the higher of the two (in percent of each fan's own range), so the fans help each other on the shared heatpipes.
    /// Curve percent means the same thing as in G-Helper's charts, except that 100% is the fan's real full speed
    /// (measured by the duty calibration) instead of the lower ceiling the firmware enforces in curve mode.
    /// Speed-ups apply immediately; slow-downs only after the target has stayed lower for DownDelaySeconds,
    /// and then only to the highest target seen in that window (Afterburner-style latch).
    /// </summary>
    public sealed class LinkedFanController
    {
        public const int FanCount = 2;
        public const float MinDuty = 20f;      // lowest calibrated duty: any non-zero speed below it runs here; 0% on a curve = fan off
        public const float PanicTempC = 92f;   // above this on either sensor: both fans 100%

        /// <summary>Curve: 8 temperatures then 8 percents (G-Helper format). Percent maps to RPM as min + (max-min)*pct.</summary>
        public byte[] CpuCurve { get; set; } = Array.Empty<byte>();
        public byte[] GpuCurve { get; set; } = Array.Empty<byte>();

        /// <summary>Per-fan bottom of the curve range in units of 100 RPM (G-Helper fan_min): 1% on a curve starts here.</summary>
        public int[] FanMin { get; set; } = { 18, 18 };

        /// <summary>Per-fan calibration: duty % -> measured steady RPM, ascending. Its top point is what 100% on a curve means.</summary>
        public (int duty, int rpm)[][] DutyMap { get; set; } = new (int, int)[FanCount][];

        /// <summary>Full speed for a fan: the RPM measured at its highest calibrated duty.</summary>
        public int MaxRpm(int fan) => DutyMap[fan] is { Length: > 0 } map ? map[^1].rpm : 0;

        /// <summary>True when curves and calibration are complete enough to drive the fans. Never engage otherwise.</summary>
        public bool IsValid(out string why)
        {
            if (CpuCurve.Length != 16) { why = "no CPU curve for this mode"; return false; }
            if (GpuCurve.Length != 16) { why = "no GPU curve for this mode"; return false; }
            for (int f = 0; f < FanCount; f++)
            {
                var map = DutyMap[f];
                if (map is null || map.Length < 3) { why = $"fan {f} not calibrated"; return false; }
                if (map[^1].duty < 100) { why = $"fan {f} calibration doesn't reach 100%"; return false; }
                for (int i = 1; i < map.Length; i++)
                    if (map[i].duty <= map[i - 1].duty || map[i].rpm <= map[i - 1].rpm) { why = $"fan {f} calibration not increasing"; return false; }
                if (FanMin[f] * 100 >= map[^1].rpm) { why = $"fan {f} minimum above its maximum"; return false; }
            }
            why = "";
            return true;
        }

        public int DownDelaySeconds { get; set; } = 5;

        /// <summary>
        /// Temperature hysteresis (Afterburner-style), per sensor: a rising temperature counts immediately, a falling
        /// one only once it is this many degrees below the highest recent value, and from then on the curve is read
        /// that many degrees above the actual temperature. Short spikes of a few degrees then don't move the fans.
        /// </summary>
        public float HysteresisC { get; set; } = 5f;

        float _heldCpu = float.NaN, _heldGpu = float.NaN;

        float Hold(ref float held, float temp)
        {
            if (float.IsNaN(held) || temp > held) held = temp;
            else if (temp < held - HysteresisC) held = temp + HysteresisC;
            return held;
        }

        readonly Queue<(double time, float pct)> _history = new();
        float _appliedPct = -1;

        /// <param name="CpuPct">CPU curve at CPU temp.</param>
        /// <param name="GpuPct">GPU curve at GPU temp (0 when the dGPU is off).</param>
        /// <param name="AppliedPct">What both fans run at, after the slow-down latch.</param>
        /// <param name="Rpm">Per-fan target RPM for AppliedPct.</param>
        public sealed record Result(float CpuTemp, float? GpuTemp, float CpuPct, float GpuPct, float AppliedPct, int[] Rpm, float[] Duty, bool Panic);

        public void Reset()
        {
            _history.Clear();
            _appliedPct = -1;
            _heldCpu = _heldGpu = float.NaN;
        }

        /// <summary>
        /// Linking happens in curve percent, i.e. relative to each fan's own range, so 100% on either curve
        /// puts both fans at their own full speed even though they top out at slightly different RPM.
        /// </summary>
        /// <param name="gpuTemp">Real GPU core temperature, or null when the dGPU is off/asleep (GPU curve then ignored).</param>
        public Result Tick(double nowSeconds, float cpuTemp, float? gpuTemp)
        {
            float cpuPct = CurvePercent(CpuCurve, Hold(ref _heldCpu, cpuTemp));
            float gpuPct = 0;
            if (gpuTemp is float g) gpuPct = CurvePercent(GpuCurve, Hold(ref _heldGpu, g));
            else _heldGpu = float.NaN;   // dGPU asleep/off: start fresh when it wakes
            float requested = Math.Max(cpuPct, gpuPct);

            bool panic = cpuTemp >= PanicTempC || (gpuTemp ?? 0) >= PanicTempC;

            _history.Enqueue((nowSeconds, requested));
            while (_history.Count > 0 && _history.Peek().time < nowSeconds - DownDelaySeconds) _history.Dequeue();

            if (_appliedPct < 0 || requested >= _appliedPct)
            {
                _appliedPct = requested;                     // up: immediately
            }
            else
            {
                // down: only once every target in the last DownDelaySeconds is below what we apply,
                // and then to the highest of those targets
                bool windowFull = _history.Peek().time <= nowSeconds - DownDelaySeconds + 1.5;
                float windowMax = _history.Max(h => h.pct);
                if (windowFull && windowMax < _appliedPct) _appliedPct = windowMax;
            }

            var rpm = new int[FanCount];
            var duty = new float[FanCount];
            for (int f = 0; f < FanCount; f++)
            {
                rpm[f] = RpmForPercent(f, _appliedPct);
                duty[f] = panic ? 100f : DutyForRpm(f, rpm[f]);
            }

            return new Result(cpuTemp, gpuTemp, cpuPct, gpuPct, _appliedPct, rpm, duty, panic);
        }

        /// <summary>Target RPM for a curve percent on this fan: fan_min at 1%, full speed at 100%. 0% -> 0 (lowest duty).</summary>
        public int RpmForPercent(int fan, float pct)
        {
            if (pct <= 0) return 0;
            int min = FanMin[fan] * 100, max = MaxRpm(fan);
            return (int)Math.Round(min + (max - min) * Math.Min(pct, 100f) / 100f);
        }

        /// <summary>Curve value converted to target RPM for that fan.</summary>
        public int CurveRpm(byte[] curve, float temp, int fan) => RpmForPercent(Math.Clamp(fan, 0, FanCount - 1), CurvePercent(curve, temp));

        /// <summary>Curve percent at temp, linear between points (G-Helper format: 8 temps, then 8 percents).</summary>
        public static float CurvePercent(byte[] curve, float temp)
        {
            if (curve.Length != 16) return 0;
            float pct;
            if (temp <= curve[0]) pct = curve[8];
            else if (temp >= curve[7]) pct = curve[15];
            else
            {
                pct = curve[15];
                for (int i = 1; i < 8; i++)
                {
                    if (temp > curve[i]) continue;
                    float t0 = curve[i - 1], t1 = curve[i];
                    float p0 = curve[i + 7], p1 = curve[i + 8];
                    pct = t1 > t0 ? p0 + (p1 - p0) * (temp - t0) / (t1 - t0) : p1;
                    break;
                }
            }
            return Math.Clamp(pct, 0f, 100f);
        }

        /// <summary>Inverse of the calibration map (linear between measured points), clamped to [MinDuty, 100]. 0 RPM = off.</summary>
        public float DutyForRpm(int fan, int rpm)
        {
            if (rpm <= 0) return 0f;   // the curve asked for 0%: fan off, same as the firmware does
            var map = DutyMap[fan];
            if (map is null || map.Length == 0) return MinDuty;
            if (rpm <= map[0].rpm) return Math.Max(MinDuty, map[0].duty);
            for (int i = 1; i < map.Length; i++)
            {
                if (rpm > map[i].rpm) continue;
                var (d0, r0) = map[i - 1];
                var (d1, r1) = map[i];
                float d = r1 > r0 ? d0 + (d1 - d0) * (float)(rpm - r0) / (r1 - r0) : d1;
                return Math.Clamp(d, MinDuty, 100f);
            }
            return 100f;
        }

        /// <summary>Parses "20:2008,30:2859,..." (EcProbe calibrate output / config value).</summary>
        public static (int duty, int rpm)[] ParseDutyMap(string s) =>
            s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
             .Select(p => p.Split(':'))
             .Select(p => (int.Parse(p[0]), int.Parse(p[1])))
             .OrderBy(p => p.Item1)
             .ToArray();
    }
}
