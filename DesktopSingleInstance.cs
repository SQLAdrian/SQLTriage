/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace SQLTriage
{
    /// <summary>
    /// One desktop window per install folder, per Windows session (lane desktop-service-folder-hang, INV-4,
    /// 2026-10-09).
    ///
    /// <para><b>Invariant.</b> A second DESKTOP launch from the same install folder signals the first window to
    /// come to the front and exits before <c>new App()</c>: it starts no service and opens no store. The headless
    /// modes (<c>--service</c>, <c>--server</c>, <c>--audit</c>, <c>--import</c>) never reach this: their branches
    /// in <c>Program.Main</c> exit first. Pinned by <c>DesktopSingleInstanceTests</c> (the name derivation and the
    /// in-process claim) and <c>DesktopSingleInstanceIlCensusTests</c> (the IL order in <c>Program.Main</c>: every
    /// headless host call, then <see cref="ClaimOrSignal"/>, then <c>new App()</c>).</para>
    ///
    /// <para><b>Names.</b> <c>Local\SQLTriage.Desktop.&lt;key&gt;</c> (mutex) and the same plus <c>.Activate</c>
    /// (auto-reset event), the key from <see cref="Data.Services.InstallFolderKey"/>, the one folder hash the
    /// audit-log append lock also uses. <c>Local\</c> is per Windows session, so a second user's desktop on the
    /// same machine is not blocked.</para>
    ///
    /// <para><b>The one log line.</b> No logger exists before <c>new App()</c>, so the SECOND process writes
    /// nothing. The FIRST process writes one Serilog line, <c>[SINGLE-INSTANCE] A second desktop launch from
    /// this folder was redirected to this window</c>, into its own app log when it receives the signal.</para>
    ///
    /// <para>Fails OPEN: if a kernel object cannot be created, the launch proceeds as before (a second window is
    /// the old behaviour, a refusal to start would be a new failure).</para>
    /// </summary>
    internal static class DesktopSingleInstance
    {
        // Held for the life of the first process: the OS releases the mutex when the process exits.
        private static Mutex? _mutex;
        private static EventWaitHandle? _activate;

        internal static string MutexName(string installDir) =>
            $@"Local\SQLTriage.Desktop.{Data.Services.InstallFolderKey.Of(installDir)}";

        internal static string ActivateEventName(string installDir) => MutexName(installDir) + ".Activate";

        /// <summary>
        /// True: this process is the first desktop for <paramref name="installDir"/> and should start the app.
        /// False: another desktop from this folder already runs; it has been signalled to come forward and this
        /// process must exit without starting anything.
        /// </summary>
        internal static bool ClaimOrSignal(string installDir)
        {
            EventWaitHandle ev;
            Mutex m;
            bool createdNew;
            try
            {
                // The event first, so it exists before the mutex does: a second launch that finds the
                // mutex taken always finds the event too.
                ev = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName(installDir));
                m = new Mutex(initiallyOwned: false, MutexName(installDir), out createdNew); // existence is the signal, not ownership
            }
            catch (Exception)
            {
                return true; // fail open: no guard rather than no start
            }

            if (!createdNew)
            {
                try
                {
                    // Lets the first window take the foreground (this process holds it, the user just
                    // launched it). It grants permission only; this process touches no foreign window.
                    AllowSetForegroundWindow(AsfwAny);
                    ev.Set();
                }
                catch (Exception) { /* best effort: the second process still exits */ }
                ev.Dispose();
                m.Dispose();
                return false;
            }

            _mutex = m;
            _activate = ev;
            var listener = new Thread(() => Listen(ev)) { IsBackground = true, Name = "SQLTriage.DesktopActivate" };
            listener.Start();
            return true;
        }

        private static void Listen(EventWaitHandle ev)
        {
            try
            {
                while (ev.WaitOne())
                {
                    var app = Application.Current;
                    if (app == null) continue;
                    app.Dispatcher.BeginInvoke(new Action(BringOwnWindowForward));
                }
            }
            catch (Exception) { /* process shutting down */ }
        }

        private static void BringOwnWindowForward()
        {
            try
            {
                Serilog.Log.Information("[SINGLE-INSTANCE] A second desktop launch from this folder was redirected to this window");
                var w = Application.Current?.MainWindow;
                if (w == null) return; // still starting: the start itself will show the window
                if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                w.Show();
                w.Activate();
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "[SINGLE-INSTANCE] could not bring the window forward");
            }
        }

        private const int AsfwAny = -1;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);
    }
}
