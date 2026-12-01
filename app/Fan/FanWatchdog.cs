using System.Collections.Concurrent;
using System.Diagnostics;

namespace GHelper.Fan
{
    /// <summary>
    /// Failsafe for linked fan control. The EC has no timeout of its own for manual fan mode, so if G-Helper dies
    /// or hangs while driving the fans, they would stay at whatever duty it last wrote. This runs as a second,
    /// tiny process ("GHelper.exe fanwatchdog", started by G-Helper, elevated like its parent) holding its own
    /// EC connection, and hands the fans back to the firmware when:
    ///   - G-Helper exits for any reason (crash, kill, normal exit): its end of our stdin pipe closes -> EOF;
    ///   - G-Helper says it's engaged but stops sending heartbeats (hung control loop).
    ///
    /// Protocol on stdin, one line each: "E" = engaged (heartbeat), "R" = released, "Q" = quit.
    /// On stdout the watchdog answers once: "READY" or "FAIL reason".
    /// </summary>
    public static class FanWatchdog
    {
        public const string Arg = "fanwatchdog";

        const int PollMs = 1000;
        // Counted in polls rather than wall-clock time, so a standby freeze of both processes can't look like a hang.
        const int MissedPollsBeforeRelease = 6;

        public static void Run()
        {
            var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            using var mailbox = new EcMailbox();

            if (!mailbox.Initialize(LinkedFans.LoadLpcIO()))
            {
                stdout.WriteLine("FAIL " + mailbox.LastError);
                return;
            }

            // Whatever state a previous crash left behind, start from firmware control.
            Release(mailbox, "watchdog start", log: false);
            stdout.WriteLine("READY");

            var lines = new BlockingCollection<string?>();
            var reader = new Thread(() =>
            {
                try
                {
                    using var stdin = new StreamReader(Console.OpenStandardInput());
                    string? line;
                    while ((line = stdin.ReadLine()) != null) lines.Add(line);
                }
                catch { }
                lines.Add(null); // EOF: parent is gone
            })
            { IsBackground = true };
            reader.Start();

            bool engaged = false;
            int missed = 0;

            while (true)
            {
                if (lines.TryTake(out string? line, PollMs))
                {
                    if (line is null)
                    {
                        Release(mailbox, "G-Helper exited");
                        return;
                    }

                    switch (line.Trim())
                    {
                        case "E": engaged = true; missed = 0; break;
                        case "R": engaged = false; missed = 0; break;
                        case "Q": Release(mailbox, "quit", log: false); return;
                    }
                    continue;
                }

                if (engaged && ++missed >= MissedPollsBeforeRelease)
                {
                    Release(mailbox, $"no heartbeat for {missed} polls");
                    engaged = false;   // G-Helper re-arms us with the next "E" if it recovers
                    missed = 0;
                }
            }
        }

        static void Release(EcMailbox mailbox, string reason, bool log = true)
        {
            bool ok = false;
            for (int i = 0; i < 5 && !ok; i++)
            {
                ok = mailbox.TrySetManual(false);
                if (!ok) Thread.Sleep(100);
            }
            if (log || !ok) Logger.WriteLine($"Fan watchdog: {reason}, firmware fan control {(ok ? "restored" : "RESTORE FAILED: " + mailbox.LastError)}");
        }

        /// <summary>G-Helper's side of the pipe.</summary>
        public sealed class Client : IDisposable
        {
            readonly Process _process;
            readonly object _writeLock = new();

            Client(Process process) => _process = process;

            public bool IsAlive
            {
                get { try { return !_process.HasExited; } catch { return false; } }
            }

            public static Client? Start(out string error)
            {
                error = "";
                Process? p = null;
                try
                {
                    var path = Environment.ProcessPath ?? Application.ExecutablePath;
                    p = Process.Start(new ProcessStartInfo(path, Arg)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                    });
                    if (p is null) { error = "process did not start"; return null; }

                    var readLine = p.StandardOutput.ReadLineAsync();
                    if (!readLine.Wait(5000)) { error = "no answer"; p.Kill(); return null; }
                    string answer = readLine.Result ?? "exited";
                    if (answer != "READY") { error = answer; try { p.Kill(); } catch { } return null; }

                    return new Client(p);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    try { p?.Kill(); } catch { }
                    return null;
                }
            }

            /// <summary>Sends a line; false if the watchdog is gone.</summary>
            bool Send(string line)
            {
                lock (_writeLock)
                {
                    try
                    {
                        _process.StandardInput.WriteLine(line);
                        _process.StandardInput.Flush();
                        return true;
                    }
                    catch { return false; }
                }
            }

            public bool Engaged() => Send("E");
            public bool Released() => Send("R");

            public void Dispose()
            {
                Send("Q");
                try { if (!_process.WaitForExit(1000)) _process.Kill(); } catch { }
                _process.Dispose();
            }
        }
    }
}
