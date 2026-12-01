using System.Reflection;
using EcProbe;
using GHelper.Fan;

// ASUS EC fan mailbox probe (ports 0x25C/0x25D). Run from an elevated terminal.
//   EcProbe.exe                 read-only: status, CPU temp, per-fan RPM vs G-Helper's ATK ACPI sensors
//   EcProbe.exe write-test      manual mode: CPU fan 50%, GPU fan 60% for 5 s, then back to automatic
//   EcProbe.exe timeout-test    manual mode: CPU fan 50%, GPU fan 70%, then no mailbox traffic for 30 s
//                               to see whether the EC drops back to automatic by itself
// Every write mode hands control back to the EC (manual off) on exit, error, or Ctrl+C,
// and aborts early if the CPU goes above 85 C.

string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "read";
var log = new List<string>();
void Out(string s) { var line = $"{DateTime.Now:HH:mm:ss} {s}"; Console.WriteLine(line); log.Add(line); }

string outFile = Path.Combine(AppContext.BaseDirectory, $"ecprobe-{mode}.txt");
const int AbortTempC = 85;
EcMailbox? ec = null;
bool manualEngaged = false;
int exitCode = 1;

void RestoreAuto(string why)
{
    if (!manualEngaged || ec is null) return;
    bool ok = ec.TrySetManual(false);
    manualEngaged = !ok;
    Out(ok ? $"Manual OFF ({why})" : $"WARNING manual off failed ({why}): {ec.LastError}");
}

Console.CancelKeyPress += (_, e) => { e.Cancel = true; RestoreAuto("Ctrl+C"); File.WriteAllLines(outFile, log); Environment.Exit(2); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreAuto("process exit");

try
{
    Out($"EcProbe mode={mode}");

    byte[] module;
    using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("LpcIO.bin")!)
    using (var ms = new MemoryStream()) { s.CopyTo(ms); module = ms.ToArray(); }
    Out($"LpcIO.bin {module.Length} bytes, sha256 {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(module)).ToLowerInvariant()}");

    ec = new EcMailbox();
    if (!ec.Initialize(module)) { Out("STOP init: " + ec.LastError); return; }

    var statuses = new List<byte>();
    for (int i = 0; i < 5; i++)
    {
        if (!ec.ReadStatus(out byte st)) { Out("STOP status: " + ec.LastError); return; }
        statuses.Add(st);
        Thread.Sleep(20);
    }
    Out("Status reads: " + string.Join(" ", statuses.Select(b => $"0x{b:X2}")));
    if (statuses.All(b => b == 0xFF)) { Out("STOP: status reads 0xFF, no mailbox at 0x25C/0x25D"); return; }

    if (!ec.TryGetSelectedFan(out int originalSelection)) { Out("STOP read selection: " + ec.LastError); return; }
    if (!ec.TryGetManual(out bool manualAtStart)) { Out("STOP read manual: " + ec.LastError); return; }
    Out($"Fan select = {originalSelection}, manual = {manualAtStart}");

    using var acpi = new AtkAcpi();
    Out(acpi.IsOpen ? "ATK ACPI open (G-Helper's sensor source)" : "ATK ACPI not available");

    // Mailbox sample (generates EC traffic) and ACPI-only sample (no mailbox traffic).
    bool MailboxSample(string label, out int cpuTemp)
    {
        cpuTemp = 0;
        if (!ec.TryGetCpuTemp(out cpuTemp)) { Out("STOP sample: " + ec.LastError); return false; }
        if (!ec.TryGetFanRpm(0, out int r0) || !ec.TryGetFanRpm(1, out int r1)) { Out("STOP sample: " + ec.LastError); return false; }
        string line = $"{label}: CPU {cpuTemp} C | mailbox CPU fan {r0} RPM, GPU fan {r1} RPM";
        if (acpi.IsOpen) line += $" | ACPI CPU fan {acpi.FanRpm(AtkAcpi.CpuFan)}, GPU fan {acpi.FanRpm(AtkAcpi.GpuFan)}";
        Out(line);
        return true;
    }

    int AcpiSample(string label)
    {
        int t = acpi.DeviceGet(AtkAcpi.TempCpu);
        Out($"{label}: CPU {t} C | ACPI CPU fan {acpi.FanRpm(AtkAcpi.CpuFan)} RPM, GPU fan {acpi.FanRpm(AtkAcpi.GpuFan)} RPM (no mailbox traffic)");
        return t;
    }

    bool Engage(float cpuDuty, float gpuDuty)
    {
        // Set duties first so the fans don't jump to a stale duty when manual turns on, then again after.
        if (!ec.TrySetDuty(0, cpuDuty) || !ec.TrySetDuty(1, gpuDuty)) { Out("STOP set duty: " + ec.LastError); return false; }
        manualEngaged = true; // from here on, always try to restore
        if (!ec.TrySetManual(true)) { Out("STOP manual on: " + ec.LastError); return false; }
        if (!ec.TrySetDuty(0, cpuDuty) || !ec.TrySetDuty(1, gpuDuty)) { Out("STOP set duty: " + ec.LastError); return false; }
        ec.TryGetManual(out bool m);
        Out($"Manual ON, CPU fan {cpuDuty}%, GPU fan {gpuDuty}% (manual register reads {m})");
        return true;
    }

    switch (mode)
    {
        case "read":
            for (int i = 1; i <= 8; i++) { if (!MailboxSample($"Sample {i}", out _)) return; Thread.Sleep(1000); }
            break;

        case "write-test":
            for (int i = 1; i <= 2; i++) { if (!MailboxSample($"Before {i}", out _)) return; Thread.Sleep(1000); }
            if (!Engage(50, 60)) return;
            for (int i = 1; i <= 5; i++)
            {
                Thread.Sleep(1000);
                if (!MailboxSample($"Manual {i}s", out int t)) return;
                if (t > AbortTempC) { Out($"ABORT: CPU {t} C > {AbortTempC} C"); break; }
            }
            RestoreAuto("test done");
            for (int i = 1; i <= 8; i++) { Thread.Sleep(1000); if (!MailboxSample($"After {i}s", out _)) return; }
            ec.TryGetManual(out bool after);
            Out($"Manual register after restore: {after}");
            break;

        case "timeout-test":
            if (!acpi.IsOpen) { Out("STOP: timeout test needs ATK ACPI to watch fans without mailbox traffic"); return; }
            for (int i = 1; i <= 2; i++) { AcpiSample($"Before {i}"); Thread.Sleep(1000); }
            if (!Engage(50, 70)) return;
            bool aborted = false;
            for (int i = 1; i <= 30; i++)
            {
                Thread.Sleep(1000);
                int t = AcpiSample($"Idle {i}s");
                if (t > AbortTempC) { Out($"ABORT: CPU {t} C > {AbortTempC} C"); aborted = true; break; }
            }
            if (!aborted)
            {
                ec.TryGetManual(out bool stillManual);
                Out(stillManual
                    ? "RESULT: EC still in manual mode after 30 s without updates (no EC-side timeout)"
                    : "RESULT: EC dropped back to automatic on its own within 30 s");
            }
            RestoreAuto("test done");
            for (int i = 1; i <= 6; i++) { Thread.Sleep(1000); AcpiSample($"After {i}s"); }
            break;

        case "calibrate":
        {
            // Duty -> steady RPM table for both fans. Never goes below 20%. Aborts on CPU temperature.
            int[] duties = { 20, 30, 40, 50, 60, 70, 80, 90, 100 };
            var table = new int[2][] { new int[duties.Length], new int[duties.Length] };
            bool abortedCal = false;
            for (int s = 0; s < duties.Length && !abortedCal; s++)
            {
                if (s == 0) { if (!Engage(duties[0], duties[0])) return; }
                else if (!ec.TrySetDuty(0, duties[s]) || !ec.TrySetDuty(1, duties[s])) { Out("STOP set duty: " + ec.LastError); return; }

                var r0 = new List<int>(); var r1 = new List<int>();
                for (int sec = 1; sec <= 6; sec++)
                {
                    Thread.Sleep(1000);
                    int t = acpi.IsOpen ? acpi.DeviceGet(AtkAcpi.TempCpu) : 0;
                    if (t > AbortTempC) { Out($"ABORT: CPU {t} C > {AbortTempC} C"); abortedCal = true; break; }
                    if (sec >= 5) // let RPM settle 4 s, then average 2 readings
                    {
                        if (!ec.TryGetFanRpm(0, out int a) || !ec.TryGetFanRpm(1, out int b)) { Out("STOP read rpm: " + ec.LastError); return; }
                        r0.Add(a); r1.Add(b);
                    }
                }
                if (abortedCal) break;
                table[0][s] = (int)r0.Average(); table[1][s] = (int)r1.Average();
                Out($"Duty {duties[s],3}%: CPU fan {table[0][s]} RPM, GPU fan {table[1][s]} RPM");
            }
            RestoreAuto("calibration done");
            if (!abortedCal)
            {
                for (int f = 0; f < 2; f++)
                    for (int s = 1; s < duties.Length; s++)
                        table[f][s] = Math.Max(table[f][s], table[f][s - 1]); // force monotonic
                Out("fan_duty_map_0 = " + string.Join(",", duties.Select((d, i) => $"{d}:{table[0][i]}")));
                Out("fan_duty_map_1 = " + string.Join(",", duties.Select((d, i) => $"{d}:{table[1][i]}")));
            }
            break;
        }

        case "survive":
        {
            // Does manual mode survive the ACPI writes G-Helper makes on a mode switch (mode set + curve upload)?
            // Re-sends the current mode and the saved curves, so the end state is unchanged.
            var cfgPath = Environment.ExpandEnvironmentVariables(@"%APPDATA%\GHelper\config.json");
            using var cfg = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfgPath));
            int GetInt(string k, int def) => cfg.RootElement.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : def;
            string? GetStr(string k) => cfg.RootElement.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            int perfMode = GetInt("performance_mode", 0);
            int baseMode = perfMode <= 2 ? perfMode : GetInt("mode_base_" + perfMode, 0);
            byte[]? Curve(string k) => GetStr(k)?.Split('-').Select(x => Convert.ToByte(x, 16)).ToArray();
            var cpuCurve = Curve($"fan_profile_cpu_{perfMode}");
            var gpuCurve = Curve($"fan_profile_gpu_{perfMode}");
            Out($"Current mode {perfMode} (base {baseMode}), CPU curve {(cpuCurve is null ? "none" : BitConverter.ToString(cpuCurve))}, GPU curve {(gpuCurve is null ? "none" : BitConverter.ToString(gpuCurve))}");

            if (!Engage(40, 40)) return;
            for (int i = 1; i <= 4; i++) { Thread.Sleep(1000); if (!MailboxSample($"Manual {i}s", out _)) return; }

            Out($"ACPI PerformanceMode = {baseMode}: result {acpi.DeviceSet(AtkAcpi.PerformanceMode, baseMode)}");
            if (cpuCurve?.Length == 16) Out($"ACPI CPU curve upload: result {acpi.DeviceSet(AtkAcpi.CpuFanCurve, cpuCurve)}");
            if (gpuCurve?.Length == 16) Out($"ACPI GPU curve upload: result {acpi.DeviceSet(AtkAcpi.GpuFanCurve, gpuCurve)}");

            for (int i = 1; i <= 5; i++)
            {
                Thread.Sleep(1000);
                ec.TryGetManual(out bool m);
                if (!MailboxSample($"After ACPI writes {i}s (manual register {m})", out _)) return;
            }
            RestoreAuto("test done");
            break;
        }

        case "gpu-temp":
        {
            // Compare ACPI GPU temperature with the NVIDIA driver's reading. No mailbox writes.
            string? Smi()
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("nvidia-smi", "--query-gpu=temperature.gpu,utilization.gpu,power.draw --format=csv,noheader")
                    { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                    using var p = System.Diagnostics.Process.Start(psi)!;
                    string o = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit(3000);
                    return o;
                }
                catch (Exception e) { return "n/a (" + e.Message + ")"; }
            }
            for (int i = 1; i <= 20; i++)
            {
                Out($"Sample {i}: ACPI CPU {acpi.DeviceGet(AtkAcpi.TempCpu)} C, ACPI GPU {acpi.DeviceGet(AtkAcpi.TempGpu)} C | nvidia-smi: {Smi()} | fans CPU {acpi.FanRpm(AtkAcpi.CpuFan)} GPU {acpi.FanRpm(AtkAcpi.GpuFan)}");
                Thread.Sleep(1000);
            }
            break;
        }

        case "linked":
        {
            // Full control loop: CPU curve on CPU temp, GPU curve on real NVIDIA temp, both fans take the higher RPM.
            int seconds = args.Length > 1 && int.TryParse(args[1], out int sArg) ? sArg : 180;

            var cfgPath = Environment.ExpandEnvironmentVariables(@"%APPDATA%\GHelper\config.json");
            using var cfg = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfgPath));
            int GetInt(string k, int def) => cfg.RootElement.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : def;
            string? GetStr(string k) => cfg.RootElement.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            byte[] Curve(string k) => GetStr(k)?.Split('-').Select(x => Convert.ToByte(x, 16)).ToArray() ?? Array.Empty<byte>();
            int perfMode = GetInt("performance_mode", 0);

            var calFile = Path.Combine(AppContext.BaseDirectory, "ecprobe-calibrate.txt");
            if (!File.Exists(calFile)) { Out("STOP: run 'calibrate' first (ecprobe-calibrate.txt missing)"); return; }
            string? MapLine(int f) => File.ReadAllLines(calFile).Select(l => l.Split($"fan_duty_map_{f} = ")).Where(p => p.Length == 2).Select(p => p[1]).LastOrDefault();

            var ctl = new LinkedFanController
            {
                CpuCurve = Curve($"fan_profile_cpu_{perfMode}"),
                GpuCurve = Curve($"fan_profile_gpu_{perfMode}"),
                FanMin = new[] { GetInt("fan_min_0", 18), GetInt("fan_min_1", 18) },
                DutyMap = new[] { LinkedFanController.ParseDutyMap(MapLine(0) ?? ""), LinkedFanController.ParseDutyMap(MapLine(1) ?? "") },
            };
            if (ctl.CpuCurve.Length != 16 || ctl.GpuCurve.Length != 16) { Out($"STOP: no saved curves for mode {perfMode}"); return; }
            if (ctl.DutyMap.Any(m => m.Length == 0)) { Out("STOP: calibration map incomplete"); return; }
            Out($"Mode {perfMode} | CPU curve {BitConverter.ToString(ctl.CpuCurve)} | GPU curve {BitConverter.ToString(ctl.GpuCurve)} | range {ctl.FanMin[0] * 100}-{ctl.MaxRpm(0)}/{ctl.MaxRpm(1)}");

            var nv = new NvGpu();
            Out($"NVIDIA GPU: {nv.Name}, state {nv.State()}");

            var clock = System.Diagnostics.Stopwatch.StartNew();
            float[] written = { -1, -1 };
            double lastAssert = -10;
            int? lastGpuTemp = null;
            int reengaged = 0;

            for (int tick = 0; tick < seconds; tick++)
            {
                int cpuT = acpi.DeviceGet(AtkAcpi.TempCpu);
                if (cpuT <= 0 || cpuT > 120) { Out($"ABORT: bad CPU temperature reading {cpuT}"); break; }

                string state = nv.State();
                int? gpuT = null;
                if (state == "active")
                {
                    gpuT = nv.Temperature() ?? lastGpuTemp; // never drop the GPU input on a failed read while it's on
                    lastGpuTemp = gpuT;
                }

                var r = ctl.Tick(clock.Elapsed.TotalSeconds, cpuT, gpuT);
                double now = clock.Elapsed.TotalSeconds;
                bool assert = now - lastAssert >= 5;

                if (!manualEngaged)
                {
                    if (!Engage(r.Duty[0], r.Duty[1])) return;
                    written = (float[])r.Duty.Clone(); lastAssert = now;
                }
                else
                {
                    for (int f = 0; f < 2; f++)
                    {
                        if (assert || Math.Abs(r.Duty[f] - written[f]) >= 1f)
                        {
                            if (!ec.TrySetDuty(f, r.Duty[f])) { Out("ABORT set duty: " + ec.LastError); goto linkedDone; }
                            written[f] = r.Duty[f];
                        }
                    }
                    if (assert) lastAssert = now;

                    if (ec.TryGetManual(out bool m) && !m)
                    {
                        if (++reengaged > 3) { Out("ABORT: EC keeps leaving manual mode"); break; }
                        Out("EC left manual mode, re-engaging");
                        manualEngaged = false;
                        continue;
                    }
                }

                Out($"t={tick,3}s CPU {cpuT}C GPU {(gpuT?.ToString() ?? "-")}C ({state}) | curves CPU {r.CpuPct:F0}% GPU {r.GpuPct:F0}% -> {r.AppliedPct:F0}% = {r.Rpm[0]}/{r.Rpm[1]} RPM | duty {r.Duty[0]:F0}%/{r.Duty[1]:F0}%{(r.Panic ? " PANIC" : "")} | actual CPU fan {acpi.FanRpm(AtkAcpi.CpuFan)} GPU fan {acpi.FanRpm(AtkAcpi.GpuFan)}");
                Thread.Sleep(1000);
            }
        linkedDone:
            RestoreAuto("linked run done");
            break;
        }

        case "watch":
        {
            // Read-only (only the fan select register is written, under the bus lock): shows whether the duty
            // register holds what G-Helper wrote or something else keeps changing it.
            int seconds = args.Length > 1 && int.TryParse(args[1], out int s) ? s : 30;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                ec.TryGetManual(out bool man);
                ec.TryGetCpuTemp(out int ct);
                bool ok0 = ec.TryGetFanState(0, out float d0, out int r0);
                bool ok1 = ec.TryGetFanState(1, out float d1, out int r1);
                Out($"t={sw.Elapsed.TotalSeconds,5:F2}s manual={(man ? 1 : 0)} CPU {ct}C | CPU fan duty {(ok0 ? d0.ToString("F0") : "?"),3}% {r0,4} RPM | GPU fan duty {(ok1 ? d1.ToString("F0") : "?"),3}% {r1,4} RPM | ACPI {acpi.FanRpm(AtkAcpi.CpuFan)}/{acpi.FanRpm(AtkAcpi.GpuFan)}");
                Thread.Sleep(250);
            }
            break;
        }

        default:
            Out("Unknown mode. Use: (none) | write-test | timeout-test | calibrate | survive | gpu-temp | linked [seconds]");
            return;
    }

    ec.TrySelectFan(originalSelection);
    exitCode = 0;
}
catch (Exception ex)
{
    Out("STOP exception: " + ex);
}
finally
{
    RestoreAuto("finally");
    File.WriteAllLines(outFile, log);
    Console.WriteLine($"\nSaved to {outFile}");
    ec?.Dispose();
    Environment.ExitCode = exitCode;
}
