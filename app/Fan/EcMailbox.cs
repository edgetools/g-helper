using System.Diagnostics;
using PawnIO;

namespace GHelper.Fan
{
    /// <summary>
    /// ASUS EC fan mailbox on I/O ports 0x25C (data) / 0x25D (command + status), accessed through the
    /// signed PawnIO LpcIO module. No dependencies on the rest of G-Helper so tools can link it directly.
    ///
    /// Transaction: drain OBF, wait IBF clear, CMD &lt;- 0xFF, CMD &lt;- cmd, DATA &lt;- each data byte,
    /// then (optionally) wait OBF and read one reply byte from DATA.
    /// The fan command is 0xDD with exactly 3 data bytes: { op, register, value }, op 0x02 = get, 0x82 = set.
    ///
    /// Registers: 0x00 CPU temp, 0x31 manual mode, 0x32 fan select, 0x33/0x34 RPM low/high, 0x35 duty (0-255).
    /// Fan 0 = CPU, fan 1 = GPU (verified on GA503QR against ATK ACPI readings).
    /// </summary>
    public sealed class EcMailbox : IDisposable
    {
        public const ushort DataPort = 0x25C;
        public const ushort CmdPort = 0x25D;

        const byte OBF = 0x01; // output buffer full: EC has a byte for us
        const byte IBF = 0x02; // input buffer full: EC hasn't consumed our last byte yet

        const byte CmdFan = 0xDD;
        const byte OpGet = 0x02;
        const byte OpSet = 0x82;

        public const byte RegCpuTemp = 0x00;
        public const byte RegManual = 0x31;
        public const byte RegFanSelect = 0x32;
        public const byte RegDuty = 0x35;
        public const byte RegRpmLow = 0x33;
        public const byte RegRpmHigh = 0x34;

        // Shared by hardware monitoring tools (HWiNFO, LibreHardwareMonitor, ...) to serialize legacy port I/O.
        const string IsaBusMutexName = @"Global\Access_ISABUS.HTP.Method";

        const int WriteReadyTimeoutMs = 100;
        const int ReplyTimeoutMs = 50;
        const int MutexTimeoutMs = 500;

        readonly PawnIOWrapper _io = new();
        Mutex? _isaMutex;

        public bool IsReady { get; private set; }

        /// <summary>Last failure, e.g. "IBF stuck before cmd 0xDD (status 0x02)".</summary>
        public string LastError { get; private set; } = "";

        public bool Initialize(byte[] lpcIoModule)
        {
            if (IsReady) return true;

            var connect = _io.Connect();
            if (connect != PawnIOWrapper.ConnectResult.OK) return Fail("PawnIO connect: " + connect);
            if (!_io.LoadModule(lpcIoModule)) return Fail("PawnIO LoadModule failed");

            // LpcIO refuses all port I/O until a Super I/O slot is selected; slot 0 (0x2E) is never used here.
            if (!_io.Execute("ioctl_select_slot", new ulong[] { 0 }, null)) return Fail("ioctl_select_slot failed");

            try { _isaMutex = new Mutex(false, IsaBusMutexName); }
            catch (Exception ex) { return Fail("ISA bus mutex: " + ex.Message); }

            IsReady = true;
            return true;
        }

        // ---------- raw port access (each returns success separately from the value) ----------

        bool InByte(ushort port, out byte value)
        {
            var output = new ulong[1];
            bool ok = _io.Execute("ioctl_pio_inb", new ulong[] { port }, output);
            value = (byte)output[0];
            return ok;
        }

        bool OutByte(ushort port, byte value) =>
            _io.Execute("ioctl_pio_outb", new ulong[] { port, value }, null);

        /// <summary>Reads the status register without sending anything to the EC.</summary>
        public bool ReadStatus(out byte status)
        {
            byte v = 0;
            bool ok = IsReady
                ? WithBusLock(() => InByte(CmdPort, out v) || Fail("ioctl_pio_inb failed on status port"))
                : Fail("not initialized");
            status = v;
            return ok;
        }

        // ---------- transaction ----------

        bool WaitStatus(Func<byte, bool> ready, int timeoutMs, string what)
        {
            var sw = Stopwatch.StartNew();
            byte status = 0;
            int spins = 0;
            while (sw.ElapsedMilliseconds <= timeoutMs)
            {
                if (!InByte(CmdPort, out status)) return Fail($"ioctl_pio_inb failed while waiting: {what}");
                if (ready(status)) return true;
                if (++spins > 64) Thread.Sleep(1); else Thread.SpinWait(50);
            }
            return Fail($"timeout: {what} (status 0x{status:X2})");
        }

        bool Drain()
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds <= WriteReadyTimeoutMs)
            {
                if (!InByte(CmdPort, out byte status)) return Fail("ioctl_pio_inb failed while draining");
                if ((status & OBF) == 0) return true;
                if (!InByte(DataPort, out _)) return Fail("ioctl_pio_inb failed reading stale byte");
            }
            return Fail("timeout: OBF stuck while draining");
        }

        bool WaitWriteReady(string what) => WaitStatus(s => (s & IBF) == 0, WriteReadyTimeoutMs, "IBF clear " + what);

        /// <summary>One complete mailbox transaction. Caller must hold the bus lock.</summary>
        bool Transact(byte cmd, ReadOnlySpan<byte> data, bool expectReply, out byte reply)
        {
            reply = 0;
            if (!Drain()) return false;
            if (!WaitWriteReady($"before 0xFF (cmd 0x{cmd:X2})")) return false;
            if (!OutByte(CmdPort, 0xFF)) return Fail("pio_outb 0xFF failed");
            if (!WaitWriteReady($"before cmd 0x{cmd:X2}")) return false;
            if (!OutByte(CmdPort, cmd)) return Fail($"pio_outb cmd 0x{cmd:X2} failed");

            for (int i = 0; i < data.Length; i++)
            {
                if (!WaitWriteReady($"before data[{i}] (cmd 0x{cmd:X2})")) return false;
                if (!OutByte(DataPort, data[i])) return Fail($"pio_outb data[{i}] failed");
            }

            if (!WaitWriteReady($"after data (cmd 0x{cmd:X2})")) return false;
            if (!expectReply) return true;

            if (!WaitStatus(s => (s & OBF) != 0, ReplyTimeoutMs, $"reply to cmd 0x{cmd:X2}")) return false;
            if (!InByte(DataPort, out reply)) return Fail("ioctl_pio_inb failed reading reply");
            return true;
        }

        bool Get(byte register, out byte value) =>
            Transact(CmdFan, stackalloc byte[] { OpGet, register, 0x00 }, true, out value);

        bool Set(byte register, byte value) =>
            Transact(CmdFan, stackalloc byte[] { OpSet, register, value }, false, out _);

        bool WithBusLock(Func<bool> action)
        {
            if (_isaMutex is null) return Fail("not initialized");
            bool locked;
            try { locked = _isaMutex.WaitOne(MutexTimeoutMs); }
            catch (AbandonedMutexException) { locked = true; }
            if (!locked) return Fail("ISA bus mutex timeout");
            try { return action(); }
            finally { _isaMutex.ReleaseMutex(); }
        }

        // ---------- public reads ----------

        public bool TryGetCpuTemp(out int celsius)
        {
            byte v = 0;
            bool ok = IsReady ? WithBusLock(() => Get(RegCpuTemp, out v)) : Fail("not initialized");
            celsius = v;
            return ok;
        }

        public bool TryGetSelectedFan(out int fan)
        {
            byte v = 0;
            bool ok = IsReady ? WithBusLock(() => Get(RegFanSelect, out v)) : Fail("not initialized");
            fan = v;
            return ok;
        }

        /// <summary>Selects the fan, then reads its RPM, all under one bus lock.</summary>
        public bool TryGetFanRpm(int fan, out int rpm)
        {
            byte hi = 0, lo = 0;
            bool ok = IsReady
                ? WithBusLock(() => Set(RegFanSelect, (byte)fan) && Get(RegRpmHigh, out hi) && Get(RegRpmLow, out lo))
                : Fail("not initialized");
            rpm = hi * 256 + lo;
            return ok;
        }

        /// <summary>Selects the fan, then reads back its duty register (0-255 scaled to %) and RPM, under one bus lock.</summary>
        public bool TryGetFanState(int fan, out float dutyPercent, out int rpm)
        {
            byte d = 0, hi = 0, lo = 0;
            bool ok = IsReady
                ? WithBusLock(() => Set(RegFanSelect, (byte)fan) && Get(RegDuty, out d) && Get(RegRpmHigh, out hi) && Get(RegRpmLow, out lo))
                : Fail("not initialized");
            dutyPercent = d * 100f / 255f;
            rpm = hi * 256 + lo;
            return ok;
        }

        /// <summary>Restores the fan selection register (e.g. to what it was before probing).</summary>
        public bool TrySelectFan(int fan) =>
            IsReady ? WithBusLock(() => Set(RegFanSelect, (byte)fan)) : Fail("not initialized");

        // ---------- control (writes) ----------

        public bool TryGetManual(out bool manual)
        {
            byte v = 0;
            bool ok = IsReady ? WithBusLock(() => Get(RegManual, out v)) : Fail("not initialized");
            manual = v != 0;
            return ok;
        }

        /// <summary>Switches the EC between manual duty control (true) and its own firmware fan curves (false).</summary>
        public bool TrySetManual(bool manual) =>
            IsReady ? WithBusLock(() => Set(RegManual, (byte)(manual ? 1 : 0))) : Fail("not initialized");

        /// <summary>Sets a fan's duty in percent (0-100). Only has an effect while manual mode is on.</summary>
        public bool TrySetDuty(int fan, float percent)
        {
            byte duty = (byte)Math.Round(255f * Math.Clamp(percent, 0f, 100f) / 100f);
            return IsReady
                ? WithBusLock(() => Set(RegFanSelect, (byte)fan) && Set(RegDuty, duty))
                : Fail("not initialized");
        }

        bool Fail(string why)
        {
            LastError = why;
            return false;
        }

        public void Dispose()
        {
            _isaMutex?.Dispose();
            _io.Dispose();
            IsReady = false;
        }
    }
}
