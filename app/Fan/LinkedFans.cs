using System.Diagnostics;
using GHelper.Gpu.NVidia;
using GHelper.Helpers;
using GHelper.Mode;

namespace GHelper.Fan
{
    /// <summary>
    /// Linked fan control (opt-in, "fan_linked"): G-Helper drives both fans directly through the EC, each fan at the
    /// higher of what the CPU curve wants for the CPU temperature and what the GPU curve wants for the real NVIDIA
    /// temperature. The control law lives in <see cref="LinkedFanController"/>, EC access in <see cref="EcMailbox"/>.
    ///
    /// Safety rules:
    ///   - engages only with valid curves for the current mode, a full duty calibration, and a live watchdog;
    ///   - hands back to the firmware (manual mode off) on display off, lid close, sleep, session end, exit,
    ///     calibration, any EC/sensor failure, and whenever something it can't explain happens;
    ///   - the watchdog process does the same if G-Helper dies or its loop stops.
    /// </summary>
    public static class LinkedFans
    {
        const int TickMs = 1000;
        const int ReassertMs = 5000;             // re-send duties even when unchanged
        const int MaxReengagesPerMinute = 3;     // firmware/ACPI turning manual off more often than this -> give up
        const int MaxConsecutiveWriteFailures = 3;
        const int LogEveryMs = 30000;
        const int CalibrationAbortTempC = 85;

        static readonly object _lock = new();       // all state + EC writes
        static readonly object _initLock = new();   // hardware setup (can take seconds: watchdog start)
        static readonly AutoResetEvent _wake = new(false);
        static readonly Stopwatch _clock = Stopwatch.StartNew();
        static readonly LinkedFanController _ctl = new();

        static EcMailbox? _mailbox;
        static FanWatchdog.Client? _watchdog;
        static Thread? _loop;

        static volatile bool _active;      // control loop should be driving the fans
        static bool _engaged;              // manual mode is on because we turned it on
        static volatile bool _paused;      // display off / lid closed / sleep
        static volatile bool _calibrating;
        static volatile bool _shutdown;

        static readonly float[] _lastDuty = { -1, -1 };
        static long _lastWriteMs, _lastLogMs;
        static int _writeFailures;
        static readonly Queue<long> _reengages = new();

        public static bool IsEnabled => AppConfig.Is("fan_linked");

        /// <summary>Linked mode with the dGPU disabled: the Eco CPU curve is the one in use (and shown).</summary>
        public static bool IsEcoCurve => IsEnabled && AppConfig.Get("gpu_mode") == AsusACPI.GPUModeEco;

        static bool? _lastEco;

        /// <summary>GPU mode switched: re-upload/re-read the curves for the new set and refresh the fan screen.</summary>
        public static void OnGpuModeChanged()
        {
            bool eco = IsEcoCurve;
            if (_lastEco == eco) return;
            bool first = _lastEco is null;
            _lastEco = eco;
            if (first || !IsEnabled) return;

            Logger.WriteLine($"Linked fans: GPU mode changed, using {(eco ? "Eco" : "dGPU on")} CPU curve");
            Task.Run(() =>
            {
                Program.modeControl.AutoFans();   // uploads the matching curves and re-applies linked control
                try { Program.settingsForm.FansInit(); } catch { }
            });
        }
        public static bool IsEngaged => _engaged;
        public static string Status { get; private set; } = "";

        public static void SetEnabled(bool enabled)
        {
            AppConfig.Set("fan_linked", enabled ? 1 : 0);
            _lastEco = IsEcoCurve;
            Program.modeControl.AutoFans();   // the CPU curve in use may change (Eco set); ends with Apply
        }

        public static byte[] LoadLpcIO()
        {
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            string name = assembly.GetName().Name + ".LpcIO.bin";
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Embedded resource '{name}' not found.");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        // ---------- calibration data (config) ----------

        static string MapKey(int fan) => "fan_duty_map_" + fan;

        public static (int duty, int rpm)[] GetDutyMap(int fan)
        {
            try { return LinkedFanController.ParseDutyMap(AppConfig.GetString(MapKey(fan)) ?? ""); }
            catch { return Array.Empty<(int, int)>(); }
        }

        /// <summary>RPM that 100% on a curve means in linked mode, or null when linked mode isn't set up for this fan.</summary>
        public static int? CurveMaxRpm(AsusFan device)
        {
            if (!IsEnabled || (device != AsusFan.CPU && device != AsusFan.GPU)) return null;
            var map = GetDutyMap((int)device);
            return map.Length > 0 && map[^1].duty >= 100 ? map[^1].rpm : null;
        }

        // ---------- state transitions ----------

        /// <summary>Re-evaluates whether to drive the fans (startup, mode/curve change, toggle, resume).</summary>
        public static void Apply(string reason)
        {
            if (_shutdown) return;

            if (!IsEnabled || _paused || _calibrating)
            {
                lock (_lock) Deactivate(!IsEnabled ? "disabled" : _paused ? "paused" : "calibrating", "");
                return;
            }

            if (!EnsureHardware(out string error))
            {
                lock (_lock) Deactivate(reason, error);
                return;
            }

            lock (_lock)
            {
                if (_paused || _calibrating || !IsEnabled) return;

                if (!AppConfig.IsApplyFans())
                {
                    Deactivate(reason, "Link fans: turn on Apply Fan Curve for this mode");
                    return;
                }

                _ctl.CpuCurve = AppConfig.GetFanConfig(AsusFan.CPU);
                _ctl.GpuCurve = AppConfig.GetFanConfig(AsusFan.GPU);
                _ctl.FanMin = new[] { FanSensorControl.GetFanMin(AsusFan.CPU), FanSensorControl.GetFanMin(AsusFan.GPU) };
                _ctl.HysteresisC = Math.Clamp(AppConfig.Get("fan_linked_hysteresis", 5), 0, 15);
                _ctl.DownDelaySeconds = Math.Clamp(AppConfig.Get("fan_linked_delay", 5), 1, 30);
                _ctl.DutyMap = new[] { GetDutyMap(0), GetDutyMap(1) };

                if (!_ctl.IsValid(out string why))
                {
                    Deactivate(reason, "Link fans: " + why + (why.Contains("calibrat") ? " (press Calibrate)" : ""));
                    return;
                }

                _ctl.Reset();
                _lastDuty[0] = _lastDuty[1] = -1;
                _writeFailures = 0;
                if (!_active) Logger.WriteLine($"Linked fans: active ({reason}), full speed {_ctl.MaxRpm(0)}/{_ctl.MaxRpm(1)} RPM");
                _active = true;
                SetStatus("");
                StartLoop();
            }
            _wake.Set();
        }

        /// <summary>Hands the fans back to the firmware until <see cref="Resume"/>. Synchronous: safe to call right before sleep.</summary>
        public static void Pause(string reason)
        {
            _paused = true;
            lock (_lock) Deactivate(reason, null);
        }

        public static void Resume(string reason)
        {
            if (!_paused) return;
            _paused = false;
            Task.Run(() => Apply(reason));
        }

        /// <summary>Final hand-back on exit. Idempotent.</summary>
        public static void Shutdown(string reason)
        {
            if (_shutdown) return;
            lock (_lock)
            {
                Deactivate(reason, null);
                _shutdown = true;
            }
            _wake.Set();
            lock (_initLock)
            {
                _watchdog?.Dispose();
                _watchdog = null;
                _mailbox?.Dispose();
                _mailbox = null;
            }
        }

        /// <summary>Caller holds _lock. Stops the loop and writes manual off if we had turned it on.</summary>
        static void Deactivate(string reason, string? status)
        {
            _active = false;
            Release(reason);
            if (status is not null) SetStatus(status);
        }

        /// <summary>Caller holds _lock.</summary>
        static void Release(string reason, bool force = false)
        {
            if (!_engaged && !force) return;
            if (_mailbox is null) { _engaged = false; return; }

            bool ok = false;
            for (int i = 0; i < 3 && !ok; i++)
            {
                ok = _mailbox.TrySetManual(false);
                if (!ok) Thread.Sleep(20);
            }

            if (ok)
            {
                _engaged = false;
                _watchdog?.Released();
                Logger.WriteLine($"Linked fans: firmware control restored ({reason})");
            }
            else
            {
                // Leave the watchdog armed: without heartbeats it restores firmware control itself.
                _engaged = false;
                Logger.WriteLine($"Linked fans: restore FAILED ({reason}): {_mailbox.LastError}, watchdog will retry");
            }
        }

        static void SetStatus(string status)
        {
            if (status != Status && status.Length > 0) Logger.WriteLine(status);
            Status = status;
            // Always push: AutoFans clears the label right before calling Apply.
            if (status.Length > 0) try { Program.settingsForm.LabelFansResult(status); } catch { }
        }

        static bool EnsureHardware(out string error)
        {
            error = "";
            lock (_initLock)
            {
                if (_shutdown) { error = "shutting down"; return false; }

                if (_mailbox is null)
                {
                    if (!ProcessHelper.IsUserAdministrator()) { error = "Link fans: needs G-Helper running as administrator"; return false; }
                    if (!ModeControl.IsPawnInstalled()) { error = "Link fans: needs the PawnIO driver"; return false; }

                    var mailbox = new EcMailbox();
                    if (!mailbox.Initialize(LoadLpcIO()))
                    {
                        error = "Link fans: EC access failed: " + mailbox.LastError;
                        mailbox.Dispose();
                        return false;
                    }
                    // Clear anything a previous crash may have left behind before deciding anything else.
                    mailbox.TrySetManual(false);
                    _mailbox = mailbox;
                    Logger.WriteLine("Linked fans: EC mailbox ready");
                }

                if (_watchdog is null || !_watchdog.IsAlive)
                {
                    _watchdog?.Dispose();
                    _watchdog = FanWatchdog.Client.Start(out string why);
                    if (_watchdog is null) { error = "Link fans: watchdog didn't start: " + why; return false; }
                    Logger.WriteLine("Linked fans: watchdog running");
                }
            }
            return true;
        }

        // ---------- control loop ----------

        static void StartLoop()
        {
            if (_loop is not null) return;
            _loop = new Thread(Loop) { IsBackground = true, Name = "LinkedFans" };
            _loop.Start();
        }

        static void Loop()
        {
            while (!_shutdown)
            {
                _wake.WaitOne(_active ? TickMs : Timeout.Infinite);
                if (_shutdown) return;
                if (!_active) continue;

                try { Tick(); }
                catch (Exception ex)
                {
                    lock (_lock) Deactivate("error", "Link fans stopped: " + ex.Message);
                    Logger.WriteLine("Linked fans: " + ex);
                }
            }
        }

        static float? ReadCpuTemp()
        {
            int t = Program.acpi.DeviceGet(AsusACPI.Temp_CPU);
            return t > 0 && t < 125 ? t : null;
        }

        /// <summary>Real NVIDIA core temperature, only while the dGPU is powered. Never the board sensor or the iGPU.</summary>
        static float? ReadGpuTemp()
        {
            if (HardwareControl.GpuControl is not NvidiaGpuControl nv || !nv.IsValid) return null;
            int? t = nv.GetActiveTemperature();
            return t is > 0 and < 125 ? t : null;
        }

        static void Tick()
        {
            // Sensor reads happen outside the lock: NVAPI can take a while and must not block a hand-back.
            float? cpuTemp = ReadCpuTemp();
            float? gpuTemp = ReadGpuTemp();

            bool watchdogAlive;
            lock (_initLock) watchdogAlive = _watchdog?.IsAlive == true;
            if (!watchdogAlive)
            {
                // Never drive the fans unguarded: hand back first, then try a fresh watchdog (it starts by
                // writing manual off itself), and re-engage on a later tick only if that worked.
                lock (_lock) Release("watchdog lost");
                if (!EnsureHardware(out string werr))
                {
                    lock (_lock) Deactivate("watchdog lost", werr);
                    return;
                }
                return;
            }

            lock (_lock)
            {
                if (!_active || _paused || _calibrating || _mailbox is null) return;

                if (cpuTemp is not float cpu)
                {
                    Deactivate("CPU temperature unavailable", "Link fans stopped: CPU temperature unavailable");
                    return;
                }

                long now = _clock.ElapsedMilliseconds;
                var r = _ctl.Tick(now / 1000.0, cpu, gpuTemp);

                if (!_engaged)
                {
                    // Arm the watchdog before taking control, so there's no moment where we own the fans unguarded.
                    if (_watchdog?.Engaged() != true || !_mailbox.TrySetManual(true))
                    {
                        Deactivate("engage failed", "Link fans: couldn't take fan control: " + _mailbox.LastError);
                        return;
                    }
                    _engaged = true;
                    _lastDuty[0] = _lastDuty[1] = -1;
                    Logger.WriteLine("Linked fans: engaged");
                }
                else
                {
                    _watchdog?.Engaged();

                    // Something else (firmware, ACPI method) may switch manual mode off. Take it back a few times,
                    // but if it keeps happening, leave the firmware in charge rather than fight it.
                    if (_mailbox.TryGetManual(out bool manual) && !manual)
                    {
                        _reengages.Enqueue(now);
                        while (_reengages.Count > 0 && _reengages.Peek() < now - 60000) _reengages.Dequeue();
                        if (_reengages.Count > MaxReengagesPerMinute)
                        {
                            Deactivate("manual mode keeps turning off", "Link fans stopped: firmware keeps taking fan control back");
                            return;
                        }
                        Logger.WriteLine("Linked fans: manual mode was turned off externally, re-engaging");
                        if (!_mailbox.TrySetManual(true)) { Deactivate("re-engage failed", "Link fans stopped: " + _mailbox.LastError); return; }
                        _lastDuty[0] = _lastDuty[1] = -1;
                    }
                }

                bool reassert = now - _lastWriteMs >= ReassertMs;
                bool wrote = false;
                for (int f = 0; f < LinkedFanController.FanCount; f++)
                {
                    float duty = r.Duty[f];

                    if (!reassert && Math.Abs(duty - _lastDuty[f]) < 1f) continue;
                    if (_mailbox.TrySetDuty(f, duty))
                    {
                        _lastDuty[f] = duty;
                        wrote = true;
                        _writeFailures = 0;
                    }
                    else if (++_writeFailures >= MaxConsecutiveWriteFailures)
                    {
                        Deactivate("EC writes failing", "Link fans stopped: " + _mailbox.LastError);
                        return;
                    }
                }
                if (wrote && reassert) _lastWriteMs = now;

                if (now - _lastLogMs >= LogEveryMs)
                {
                    _lastLogMs = now;
                    _mailbox.TryGetFanRpm(0, out int ec0);
                    _mailbox.TryGetFanRpm(1, out int ec1);
                    int acpi0 = Program.acpi.GetFan(AsusFan.CPU) * 100, acpi1 = Program.acpi.GetFan(AsusFan.GPU) * 100;
                    Logger.WriteLine($"Linked fans: CPU {cpu}C GPU {(gpuTemp?.ToString() ?? "off")}C | curves {r.CpuPct:0}/{r.GpuPct:0}% -> {r.AppliedPct:0}% = {r.Rpm[0]}/{r.Rpm[1]} RPM" +
                                     $" | duty {r.Duty[0]:0}/{r.Duty[1]:0}%{(r.Panic ? " PANIC" : "")} | EC RPM {ec0}/{ec1} | ACPI RPM {acpi0}/{acpi1}");
                }
            }
        }

        // ---------- calibration ----------

        // Top-down: starts at full speed, so calibrating while hot cools things down instead of heating them up.
        static readonly int[] CalibrationDuties = { 100, 90, 80, 70, 60, 50, 40, 30, 20 };
        const int SettleSeconds = 6;   // fans coast down more slowly than they spin up

        /// <summary>
        /// Measures steady RPM at each duty for both fans and stores it as fan_duty_map_N. Never sends 0%.
        /// Aborts (keeping the old map) if a sensor goes above 85C, the lid closes / display turns off,
        /// or the EC misbehaves. Always restores firmware control at the end.
        /// </summary>
        public static Task CalibrateAsync(Action<string> progress) => Task.Run(() =>
        {
            if (!EnsureHardware(out string error)) { progress(error); return; }

            lock (_lock)
            {
                _calibrating = true;
                Deactivate("calibration", null);
            }

            var maps = new List<(int duty, int rpm)>[] { new(), new() };
            string result;

            try
            {
                result = RunCalibration(maps, progress);
            }
            catch (Exception ex)
            {
                result = "Calibration failed: " + ex.Message;
            }
            finally
            {
                lock (_lock)
                {
                    _engaged = true;   // force the manual-off write regardless of how we got here
                    Release("calibration finished", force: true);
                    _calibrating = false;
                }
            }

            progress(result);
            Logger.WriteLine(result);
            Apply("calibration done");
        });

        static string RunCalibration(List<(int duty, int rpm)>[] maps, Action<string> progress)
        {
            var mailbox = _mailbox!;

            if (_watchdog?.Engaged() != true) return "Calibration failed: watchdog not running";
            if (!mailbox.TrySetManual(true)) return "Calibration failed: " + mailbox.LastError;
            lock (_lock) _engaged = true;

            foreach (int duty in CalibrationDuties)
            {
                for (int f = 0; f < 2; f++)
                    if (!mailbox.TrySetDuty(f, duty)) return "Calibration failed: " + mailbox.LastError;

                // settle
                for (int s = 0; s < SettleSeconds; s++)
                {
                    Thread.Sleep(1000);
                    _watchdog?.Engaged();
                    if (_paused || _shutdown) return "Calibration cancelled";
                    float cpu = ReadCpuTemp() ?? 0, gpu = ReadGpuTemp() ?? 0;
                    if (cpu >= CalibrationAbortTempC || gpu >= CalibrationAbortTempC)
                        return $"Calibration stopped: too hot (CPU {cpu}C, GPU {gpu}C). Let it cool and try again.";
                    progress($"Calibrating linked fans: {duty}% ({SettleSeconds - s}s)");
                }

                // measure: average of a few samples per fan
                for (int f = 0; f < 2; f++)
                {
                    int sum = 0, n = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        if (mailbox.TryGetFanRpm(f, out int rpm) && rpm > 0 && rpm < 12000) { sum += rpm; n++; }
                        Thread.Sleep(150);
                    }
                    if (n == 0) return $"Calibration failed: no RPM reading for fan {f}";
                    maps[f].Add((duty, sum / n));
                }
                progress($"Calibrating linked fans: {duty}% -> {maps[0][^1].rpm}/{maps[1][^1].rpm} RPM");
            }

            for (int f = 0; f < 2; f++)
                maps[f].Sort((a, b) => a.duty.CompareTo(b.duty));

            for (int f = 0; f < 2; f++)
                for (int i = 1; i < maps[f].Count; i++)
                    if (maps[f][i].rpm <= maps[f][i - 1].rpm)
                        return $"Calibration rejected: fan {f} didn't speed up between {maps[f][i - 1].duty}% and {maps[f][i].duty}%";

            for (int f = 0; f < 2; f++)
                AppConfig.Set(MapKey(f), string.Join(",", maps[f].Select(p => $"{p.duty}:{p.rpm}")));

            return $"Linked fans calibrated - full speed CPU: {maps[0][^1].rpm}, GPU: {maps[1][^1].rpm}";
        }
    }
}
