using System;
using System.Drawing;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace AiUsage
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (Array.IndexOf(args, "--claude-status") >= 0)
                return Providers.CaptureClaudeStatus(Console.In);

            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiUsage");
            if (Array.IndexOf(args, "--diagnose") >= 0)
                return AppState.Diagnose(directory);

            int? workerExitCode = Worker.Run(directory, args);
            if (workerExitCode.HasValue)
                return workerExitCode.Value;

            string instanceName;
            using (var identity = WindowsIdentity.GetCurrent())
                instanceName = @"Local\AiUsage." + identity.User.Value;

            using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Show"))
            using (var mutex = new Mutex(false, instanceName + ".Instance"))
            {
                if (!TryAcquire(mutex))
                {
                    showSignal.Set();
                    return 0;
                }

                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (var app = new TrayApplication(new AppState(directory), showSignal))
                        Application.Run(app);
                    return 0;
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        private static bool TryAcquire(Mutex mutex)
        {
            try { return mutex.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }
        }
    }

    internal sealed class TrayApplication : ApplicationContext
    {
        private readonly AppState state;
        private readonly Dashboard dashboard;
        private readonly Icon applicationIcon;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly RegisteredWaitHandle showWait;
        private bool exiting;

        internal TrayApplication(AppState state, EventWaitHandle showSignal)
        {
            this.state = state;
            dashboard = new Dashboard(state);
            applicationIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (applicationIcon != null)
                dashboard.Icon = applicationIcon;
            dashboard.TopMost = state.Pinned;
            state.Attach(dashboard);
            dashboard.FormClosing += OnFormClosing;
            MainForm = dashboard;

            menu = new ContextMenuStrip();
            menu.Items.Add("Open dashboard", null, delegate { ShowDashboard(); });
            menu.Items.Add("Refresh now", null, delegate { state.RefreshNow(); });
            menu.Items.Add("Settings", null, delegate
            {
                ShowDashboard();
                state.ShowSettings(dashboard);
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { Exit(); });

            tray = new NotifyIcon
            {
                Icon = dashboard.Icon,
                Text = "AI Usage",
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.MouseDoubleClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                    ShowDashboard();
            };

            if (state.StartVisible)
                dashboard.Show();

            // Keep a UI dispatch handle even when the app starts in the tray.
            var handle = dashboard.Handle;
            showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, OnShowSignal, null, Timeout.Infinite, false);
            dashboard.BeginInvoke((MethodInvoker)state.RefreshNow);
        }

        private void OnShowSignal(object state, bool timedOut)
        {
            try { dashboard.BeginInvoke((MethodInvoker)ShowDashboard); }
            catch (InvalidOperationException) { }
        }

        private void ShowDashboard()
        {
            if (exiting)
                return;

            bool wasHidden = !dashboard.Visible;
            if (dashboard.WindowState == FormWindowState.Minimized)
                dashboard.WindowState = FormWindowState.Normal;
            if (wasHidden)
            {
                state.RestorePosition();
                dashboard.Show();
                state.Save();
            }
            dashboard.Activate();
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (exiting)
                return;

            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                state.HideWindow();
            }
            else
            {
                exiting = true;
                state.Save();
                state.Stop();
                tray.Visible = false;
            }
        }

        private void Exit()
        {
            if (exiting)
                return;

            exiting = true;
            state.SaveForRelaunch();
            state.Stop();
            tray.Visible = false;
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                showWait.Unregister(null);
                tray.Visible = false;
                tray.Dispose();
                menu.Dispose();
                state.Dispose();
            }
            base.Dispose(disposing);
            if (disposing && applicationIcon != null)
                applicationIcon.Dispose();
        }
    }
}
