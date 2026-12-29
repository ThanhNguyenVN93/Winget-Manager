using System;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace frm_winget_upgrade
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Must be registered before any Guna type is loaded by the JIT.
            // When the EXE runs without side-by-side DLL files the CLR fires
            // AssemblyResolve and we load the DLLs from embedded resources.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (!IsOsSupported())
            {
                MessageBox.Show(
                    "Winget Manager requires Windows 10 version 1903 (Build 18362) or later.\n\n" +
                    "This requirement exists because the app depends on the Windows Package Manager " +
                    "(winget CLI), which is only available on Windows 10 1903+ and Windows 11.",
                    "Unsupported Operating System",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                Environment.Exit(0);
                return;
            }

            Application.ThreadException               += (s, e) => ShowFatalError(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                { if (e.ExceptionObject is Exception ex) ShowFatalError(ex); };

            using (var instanceLock = new Mutex(false, @"Local\WingetManager_SingleInstance"))
            {
                if (!TryAcquire(instanceLock))
                {
                    MessageBox.Show("Winget Manager is already running.", "Winget Manager",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                bool startInTray = Array.IndexOf(args, "--tray") >= 0;
                try { Application.Run(new Form1(startInTray)); }
                catch (Exception ex) { ShowFatalError(ex); }
            }
        }

        // The short wait covers a relaunch (admin elevation, self-update) where the previous
        // process is still shutting down and hasn't released the lock yet.
        private static bool TryAcquire(Mutex instanceLock)
        {
            try { return instanceLock.WaitOne(3000); }
            catch (AbandonedMutexException) { return true; }
        }

        private static bool IsOsSupported()
        {
            // Windows 10 1903 = 10.0.18362 | Windows 11 = 10.0.22000+
            var v = Environment.OSVersion.Version;
            return v.Major > 10 || (v.Major == 10 && v.Build >= 18362);
        }

        private static Assembly ResolveEmbeddedAssembly(object sender, ResolveEventArgs args)
        {
            string name         = new AssemblyName(args.Name).Name;
            string resourceName = "frm_winget_upgrade." + name + ".dll";
            using (var stream = Assembly.GetExecutingAssembly()
                                        .GetManifestResourceStream(resourceName))
            {
                if (stream == null) return null;
                using (var ms = new System.IO.MemoryStream())
                {
                    stream.CopyTo(ms);
                    return Assembly.Load(ms.ToArray());
                }
            }
        }

        private static void ShowFatalError(Exception ex) =>
            MessageBox.Show(
                "An unexpected error has occurred and the application must close.\n\n" +
                ex.Message + "\n\n" + ex.StackTrace,
                "Winget Manager — Fatal Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
    }
}
