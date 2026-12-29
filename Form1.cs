using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Guna.UI2.WinForms;

namespace frm_winget_upgrade
{
    public partial class Form1 : Form
    {
        private const int SIDEBAR_EXPANDED      = ThemeConstants.SidebarWidthExpanded;
        private const int SIDEBAR_COLLAPSED     = ThemeConstants.SidebarWidthCollapsed;
        private const int RESPONSIVE_BREAKPOINT = ThemeConstants.ResponsiveBreakpointSmall;

        // Column indices — reconfigured per view
        private const int COL_SELECT    = 0;
        private const int COL_NAME      = 1;
        private const int COL_ID        = 2;
        private const int COL_VERSION   = 3;
        private const int COL_AVAILABLE = 4;
        private const int COL_TRACK     = 5;   // Updates view
        private const int COL_STATUS    = 6;   // Updates view
        private const int COL_SOURCE    = 4;   // Installed view (reuses slot 4)

        private const string PENDING_RESTART_STATUS = "↻ Close app to finish";

        private const int LOG_MAX_LINES  = 1000;
        private const int LOG_KEEP_LINES = 500;

        private static readonly Font StatusCellFont = new Font("Segoe UI", 8.5F, FontStyle.Bold);

        private readonly WingetService       _service       = new WingetService();
        private readonly UpdateService       _updateService = new UpdateService();
        private          List<WingetPackage> _allPackages = new List<WingetPackage>();
        private          Guna2Button         _btnAction;   // upgrade or uninstall depending on view
        private          bool                _sidebarCollapsed;
        private          bool                _isBusy;
        private          CancellationTokenSource _cts;
        private          CancellationTokenSource _viewLoadCts;
        private          CancellationTokenSource _scanCts;
        private          long                _controlLockOpId;
        private          HashSet<string>     _busyTargetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private          Panel              _settingsPanel;
        private          string              _activeView = "Dashboard";
        private          List<WingetPackage> _updatePackages = new List<WingetPackage>();
        private          int                 _contextRowIndex = -1;

        private static readonly string _updateLogFilePath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                         "WingetManager", "update.log");
        private static readonly string _uninstallLogFilePath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                         "WingetManager", "uninstaller.log");
        private static readonly object _logFileLock = new object();

        // Scans, settings, and upgrades write to update.log by default; an uninstall session
        // switches this to uninstaller.log for its duration so log entries land in the file
        // that matches what's actually happening, instead of one generically-named file.
        private string _currentLogFilePath = _updateLogFilePath;

        private readonly System.Windows.Forms.Timer _resizeDebounce;
        private readonly System.Windows.Forms.Timer _searchDebounce;
        private readonly System.Windows.Forms.Timer _elapsedTimer;
        private          DateTime                   _elapsedStartedAt;

        private readonly bool       _startInTray;
        private          NotifyIcon _trayIcon;
        private          bool       _allowExit;
        private          bool       _exitAfterCancel;

        public Form1() : this(false) { }

        public Form1(bool startInTray)
        {
            _startInTray = startInTray;
            InitializeComponent();
            using (var s = System.Reflection.Assembly.GetExecutingAssembly()
                               .GetManifestResourceStream("frm_winget_upgrade.winget_manager.ico"))
                if (s != null) this.Icon = new System.Drawing.Icon(s);
            _resizeDebounce       = new System.Windows.Forms.Timer { Interval = 150 };
            _resizeDebounce.Tick += ResizeDebounce_Tick;
            _searchDebounce       = new System.Windows.Forms.Timer { Interval = 200 };
            _searchDebounce.Tick += SearchDebounce_Tick;
            _elapsedTimer         = new System.Windows.Forms.Timer { Interval = 1000 };
            _elapsedTimer.Tick   += ElapsedTimer_Tick;
            if (_startInTray)
            {
                this.WindowState   = FormWindowState.Minimized;
                this.ShowInTaskbar = false;
            }
            this.Load        += Form1_Load;
            this.Resize      += Form1_Resize;
            this.FormClosing += Form1_FormClosing;
        }

        private async void Form1_Load(object sender, EventArgs e)
        {
            if (_startInTray) this.Hide();

            if (!IsRunningAsAdministrator())
            {
                // Started unattended at logon (via the registry fallback, since the scheduled
                // task already runs elevated) — relaunch elevated without an interactive prompt.
                if (_startInTray)
                {
                    TryRestartAsAdministrator(_startInTray);
                    Application.Exit();
                    return;
                }

                var choice = MessageBox.Show(
                    "Winget Manager requires Administrator privileges to install " +
                    "and upgrade system packages.\n\n" +
                    "Would you like to restart the application as Administrator now?",
                    "Administrator Privileges Required",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button1);

                if (choice == DialogResult.Yes) TryRestartAsAdministrator(_startInTray);
                Application.Exit();
                return;
            }

            try
            {
                ApplyTheme(this);
                InitializeUpdatesGrid();
                EnableGridDoubleBuffering(packagesGrid);
                SetupEventHandlers();
                WarnIfElevatedAsOtherUser();

                if (_startInTray)
                {
                    SetupTrayIcon();
                    await ScanForUpdatesAsync();
                    NotifyTrayUpdateResult();
                    return;
                }

                // Check the app itself first — if the user accepts, DownloadAndApplyUpdateAsync
                // exits the process before we'd ever reach the package scan below, so there's
                // no point scanning winget packages just to throw the results away on restart.
                await ShowWhatsNewIfUpdatedAsync();
                await CheckForAppUpdateAsync(silent: true);
                await ScanForUpdatesAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Startup error:\n\n{ex.Message}\n\n{ex.StackTrace}",
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (_trayIcon != null && !_allowExit)
            {
                e.Cancel = true;
                this.Hide();
                return;
            }

            if (_isBusy)
            {
                var choice = MessageBox.Show(
                    "An operation is in progress. Are you sure you want to exit?",
                    "Operation In Progress",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (choice == DialogResult.No) { e.Cancel = true; return; }

                // Closing right away would leave the upgrade loop writing into disposed controls;
                // stop winget first and let the loop close the form once it has unwound.
                if (_cts != null)
                {
                    e.Cancel         = true;
                    _exitAfterCancel = true;
                    _cts.Cancel();
                    AddLogEntry("Stopping the current operation before exiting…", ThemeColors.WarningOrange);
                    SetActionEnabled(false);
                    return;
                }
            }

            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            _viewLoadCts?.Cancel();
            _viewLoadCts?.Dispose();
            _viewLoadCts = null;
            _resizeDebounce.Dispose();
            _searchDebounce.Dispose();
            _elapsedTimer.Dispose();
            _trayIcon?.Dispose();
        }

        // ── System tray ───────────────────────────────────────────────────────

        private void SetupTrayIcon()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Winget Manager", null, (s, e) => RestoreFromTray());
            menu.Items.Add("Check for Updates Now", null, async (s, e) =>
            {
                if (!IsIdle()) return;
                await RestartScanAsync();
                NotifyTrayUpdateResult();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => { _allowExit = true; Close(); });

            _trayIcon = new NotifyIcon
            {
                Icon             = this.Icon,
                Text             = "Winget Manager",
                Visible          = true,
                ContextMenuStrip = menu
            };
            _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
        }

        private void RestoreFromTray()
        {
            this.Show();
            this.ShowInTaskbar = true;
            this.WindowState   = FormWindowState.Normal;
            this.Activate();
        }

        private void NotifyTrayUpdateResult()
        {
            if (_trayIcon == null || IsDisposed) return;
            if (_updatePackages.Count > 0)
                _trayIcon.ShowBalloonTip(5000, "Winget Manager",
                    $"{_updatePackages.Count} update(s) available.", ToolTipIcon.Info);
        }

        private static bool IsRunningAsAdministrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        // UAC "over-the-shoulder" elevation (a standard user typing an admin's password) runs the
        // app as that admin: settings, logs, exclusions, PATH repair and per-user winget packages
        // then belong to the admin account, not to the person at the keyboard.
        private void WarnIfElevatedAsOtherUser()
        {
            string sessionUser = GetSessionUserName();
            if (string.IsNullOrEmpty(sessionUser) ||
                string.Equals(sessionUser, Environment.UserName, StringComparison.OrdinalIgnoreCase)) return;

            AddLogEntry($"⚠ Running as \"{Environment.UserName}\" while \"{sessionUser}\" is signed in — settings, " +
                        "logs and per-user packages apply to the administrator account, not yours.", ThemeColors.WarningOrange);
        }

        private static string GetSessionUserName()
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                const int WTS_CURRENT_SESSION = -1, WTSUserName = 5;
                if (!WTSQuerySessionInformation(IntPtr.Zero, WTS_CURRENT_SESSION, WTSUserName, out buffer, out _))
                    return null;
                return System.Runtime.InteropServices.Marshal.PtrToStringUni(buffer);
            }
            catch { return null; }
            finally
            {
                if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
            }
        }

        [System.Runtime.InteropServices.DllImport("wtsapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass,
                                                              out IntPtr buffer, out int bytesReturned);

        [System.Runtime.InteropServices.DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);

        private static void TryRestartAsAdministrator(bool startInTray)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName        = Application.ExecutablePath,
                    Arguments       = startInTray ? "--tray" : string.Empty,
                    UseShellExecute = true,
                    Verb            = "runas"
                });
            }
            catch { }
        }

        // ── Resize debounce ───────────────────────────────────────────────────

        private void Form1_Resize(object sender, EventArgs e)
        {
            _resizeDebounce.Stop();
            _resizeDebounce.Start();
        }

        private void ResizeDebounce_Tick(object sender, EventArgs e)
        {
            _resizeDebounce.Stop();
            ApplyResponsiveLayout();
        }

        private void ApplyResponsiveLayout()
        {
            if (this.ClientSize.Width < RESPONSIVE_BREAKPOINT && !_sidebarCollapsed)
                CollapseSidebar();
            else if (this.ClientSize.Width >= RESPONSIVE_BREAKPOINT && _sidebarCollapsed)
                ExpandSidebar();

            if (_activeView == "Logs")
                logOutput.Size = new Size(
                    mainContentPanel.ClientSize.Width  - 24,
                    mainContentPanel.ClientSize.Height - 105 - 12);
            else if (_activeView == "Settings" && _settingsPanel != null)
                _settingsPanel.Size = new Size(mainContentPanel.ClientSize.Width - 24, 370);
        }

        // ── Grid initialisation ───────────────────────────────────────────────

        private void InitializeUpdatesGrid()
        {
            packagesGrid.Columns.Clear();

            packagesGrid.Columns.Add(new DataGridViewCheckBoxColumn
            {
                Name               = "Select",
                HeaderText         = "✓",
                Width              = 40,
                TrueValue          = true,
                FalseValue         = false,
                IndeterminateValue = false,
                ReadOnly           = false
            });

            var cols = new[]
            {
                new { H = "Package",   W = 215, Fill = false },
                new { H = "ID",        W = 180, Fill = false },
                new { H = "Version",   W =  90, Fill = false },
                new { H = "Available", W =  90, Fill = false },
                new { H = "Track",     W = 120, Fill = false },
                new { H = "Status",    W = 100, Fill = true  }
            };

            foreach (var c in cols)
            {
                packagesGrid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name         = c.H,
                    HeaderText   = c.H,
                    Width        = c.W,
                    AutoSizeMode = c.Fill
                        ? DataGridViewAutoSizeColumnMode.Fill
                        : DataGridViewAutoSizeColumnMode.None,
                    ReadOnly = true,
                    SortMode = DataGridViewColumnSortMode.Automatic
                });
            }
        }

        private void InitializeInstalledGrid()
        {
            packagesGrid.Columns.Clear();

            packagesGrid.Columns.Add(new DataGridViewCheckBoxColumn
            {
                Name               = "Select",
                HeaderText         = "✓",
                Width              = 40,
                TrueValue          = true,
                FalseValue         = false,
                IndeterminateValue = false,
                ReadOnly           = false
            });

            var cols = new[]
            {
                new { H = "Package", W = 240, Fill = false },
                new { H = "ID",      W = 220, Fill = false },
                new { H = "Version", W = 110, Fill = false },
                new { H = "Source",  W = 100, Fill = true  }
            };

            foreach (var c in cols)
            {
                packagesGrid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name         = c.H,
                    HeaderText   = c.H,
                    Width        = c.W,
                    AutoSizeMode = c.Fill
                        ? DataGridViewAutoSizeColumnMode.Fill
                        : DataGridViewAutoSizeColumnMode.None,
                    ReadOnly = true,
                    SortMode = DataGridViewColumnSortMode.Automatic
                });
            }
        }

        // ── Event wiring ──────────────────────────────────────────────────────

        private void SetupEventHandlers()
        {
            btnCheckUpdates.Click += BtnScanUpdates_Click;
            btnRefresh.Click      += BtnRefresh_Click;
            btnSettings.Click     += (s, e) => { HighlightNavButton(navSettings); NavigateTo("Settings", "Configure Winget Manager preferences"); };
            searchBox.TextChanged += SearchBox_TextChanged;
            packagesGrid.ColumnHeaderMouseClick       += PackagesGrid_HeaderClick;
            packagesGrid.CurrentCellDirtyStateChanged += PackagesGrid_CurrentCellDirtyStateChanged;
            packagesGrid.CellValueChanged             += PackagesGrid_CellValueChanged;
            packagesGrid.CellFormatting                += PackagesGrid_CellFormatting;
            BuildGridContextMenu();

            WireNavButton(navDashboard, "Dashboard",          "Overview of your package management system");
            WireNavButton(navInstalled, "Installed Packages", "Manage and update your Windows packages");
            WireNavButton(navUpdates,   "Available Updates",  "Packages ready for update");
            WireNavButton(navSettings,  "Settings",           "Configure Winget Manager preferences");
            navLogs.Click += (s, e) => OpenFeedbackForm();

            int btnX = overallProgress.Right + ThemeConstants.Spacing8;
            int btnW = mainContentPanel.ClientSize.Width - ThemeConstants.Spacing12 - btnX;

            _btnAction = new Guna2Button
            {
                Name         = "btnAction",
                Text         = "⬆  Upgrade Selected",
                Location     = new Point(btnX, overallProgress.Top),
                Size         = new Size(Math.Max(btnW, 80), overallProgress.Height),
                Anchor       = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                FillColor    = ThemeColors.ElectricBlue,
                ForeColor    = Color.Black,
                Font         = new Font("Segoe UI", 9F, FontStyle.Bold),
                BorderRadius = ThemeConstants.CornerMedium,
                BorderColor  = Color.Transparent,
                Enabled      = false
            };
            _btnAction.DisabledState.FillColor = Color.FromArgb(48, 48, 48);
            _btnAction.DisabledState.ForeColor = Color.FromArgb(90, 90, 90);
            _btnAction.Click += BtnAction_Click;
            mainContentPanel.Controls.Add(_btnAction);
        }

        private void BuildGridContextMenu()
        {
            var menu = new ContextMenuStrip
            {
                BackColor = ThemeColors.DarkCharcoal,
                ForeColor = ThemeColors.SecondaryText
            };
            var itemExclude = new ToolStripMenuItem("🚫  Exclude from updates");
            itemExclude.Click += (s, e) => ExcludeRow(_contextRowIndex);
            var itemNotes = new ToolStripMenuItem("📝  What's new");
            itemNotes.Click += async (s, e) => await ShowReleaseNotesAsync(_contextRowIndex);
            var itemRetry = new ToolStripMenuItem("🔁  Select all failed");
            itemRetry.Click += (s, e) => SelectFailedRows();
            var itemUnpin = new ToolStripMenuItem("📌  Remove version pin");
            itemUnpin.Click += async (s, e) => await RemovePinAsync(_contextRowIndex);
            var itemPins = new ToolStripMenuItem("📋  Show pinned packages");
            itemPins.Click += async (s, e) => await ShowPinListAsync();
            var itemLocked = new ToolStripMenuItem("🔓  Select version-locked too");
            itemLocked.Click += (s, e) => SelectVersionLockedRows();
            menu.Items.Add(itemNotes);
            menu.Items.Add(itemUnpin);
            menu.Items.Add(itemPins);
            menu.Items.Add(itemLocked);
            menu.Items.Add(itemRetry);
            menu.Items.Add(itemExclude);
            packagesGrid.CellMouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right || e.RowIndex < 0 || _isBusy) return;
                _contextRowIndex = e.RowIndex;
                packagesGrid.ClearSelection();
                packagesGrid.Rows[e.RowIndex].Selected = true;
                menu.Show(Cursor.Position);
            };
        }

        // Drops winget's version pin for the row's package so it can be upgraded again.
        private async Task RemovePinAsync(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= packagesGrid.Rows.Count || _isBusy) return;

            string id   = packagesGrid.Rows[rowIndex].Cells[COL_ID].Value?.ToString();
            string name = packagesGrid.Rows[rowIndex].Cells[COL_NAME].Value?.ToString();
            if (string.IsNullOrWhiteSpace(id)) return;

            _isBusy = true;
            SetControlsEnabled(false);
            AddLogEntry($"Removing version pin for {name} [{id}]…", ThemeColors.InfoBlue);
            try
            {
                bool ok = await _service.RemovePinAsync(id, CancellationToken.None, new Progress<string>(AppendRawLog));
                if (IsDisposed) return;

                if (ok)
                    AddLogEntry($"✓ Pin removed for {name} — tick it and press Upgrade Selected.", ThemeColors.SuccessGreen);
                else
                    AddLogEntry($"{name} has no winget pin (or it couldn't be removed). A \"Version-locked\" " +
                                "label only means the Id ends in a version number — it is skipped by Select All, " +
                                "but you can tick it and upgrade directly.", ThemeColors.WarningOrange);
            }
            finally
            {
                _isBusy = false;
                if (!IsDisposed) SetControlsEnabled(true);
            }
        }

        private async Task ShowPinListAsync()
        {
            if (_isBusy) return;
            AddLogEntry("Reading winget pin list…", ThemeColors.InfoBlue);
            string raw = await _service.GetPinListAsync();
            if (IsDisposed) return;

            foreach (var line in raw.Replace("\r", string.Empty).Split('\n'))
                if (!string.IsNullOrWhiteSpace(line) && line.Any(char.IsLetterOrDigit))
                    AppendRawLog(line.TrimEnd());
        }

        // Select-all skips version-locked rows on purpose; this ticks them as well.
        private void SelectVersionLockedRows()
        {
            if (_activeView == "Installed Packages") return;   // no Track column there
            int n = 0;
            foreach (DataGridViewRow row in packagesGrid.Rows)
            {
                if (!row.Visible || row.Cells[COL_SELECT].ReadOnly ||
                    string.IsNullOrEmpty(row.Cells[COL_TRACK].Value?.ToString())) continue;
                row.Cells[COL_SELECT].Value = true;
                n++;
            }
            AddLogEntry(n == 0 ? "No version-locked packages in this list."
                               : $"{n} version-locked package(s) selected.", ThemeColors.InfoBlue);
            UpdateActionButtonEnabled();
        }

        // Ticks every row whose last upgrade failed so "Upgrade Selected" retries them together.
        private void SelectFailedRows()
        {
            if (_activeView == "Installed Packages") return;
            int n = 0;
            foreach (DataGridViewRow row in packagesGrid.Rows)
            {
                if (!row.Visible || row.Cells[COL_SELECT].ReadOnly) continue;
                if (row.Cells[COL_STATUS].Value?.ToString().Contains("Failed") != true) continue;
                row.Cells[COL_SELECT].Value = true;
                n++;
            }
            AddLogEntry(n == 0 ? "No failed packages to retry." : $"{n} failed package(s) selected for retry.",
                        ThemeColors.InfoBlue);
            UpdateActionButtonEnabled();
        }

        private async Task ShowReleaseNotesAsync(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= packagesGrid.Rows.Count) return;

            string id   = packagesGrid.Rows[rowIndex].Cells[COL_ID].Value?.ToString();
            string name = packagesGrid.Rows[rowIndex].Cells[COL_NAME].Value?.ToString();
            if (string.IsNullOrWhiteSpace(id)) return;
            AddLogEntry($"Fetching release notes for {name}…", ThemeColors.InfoBlue);

            ReleaseNotes notes;
            try { notes = await _service.GetReleaseNotesAsync(id); }
            catch (Exception ex)
            {
                AddLogEntry($"Could not fetch release notes: {ex.Message}", ThemeColors.ErrorRed);
                return;
            }
            if (IsDisposed) return;

            string link = !string.IsNullOrEmpty(notes.Url) ? notes.Url : notes.Homepage;
            string body = !string.IsNullOrEmpty(notes.Notes)
                ? notes.Notes
                : "winget has no release notes for this package." +
                  (string.IsNullOrEmpty(link) ? string.Empty : "\r\n\r\nYou can check the publisher's page instead.");

            var choice = ReleaseNotesDialog.Show(this, "What's new", $"{name}  [{id}]", body,
                string.IsNullOrEmpty(link) ? null : "Open link", "Close");

            if (choice == DialogResult.Yes && !string.IsNullOrEmpty(link))
                OpenUrl(link);
        }

        private void ExcludeRow(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= packagesGrid.Rows.Count) return;

            string id   = packagesGrid.Rows[rowIndex].Cells[COL_ID].Value?.ToString();
            string name = packagesGrid.Rows[rowIndex].Cells[COL_NAME].Value?.ToString();
            if (!ExcludedPackages.Add(id)) return;

            AddLogEntry($"{name} [{id}] excluded from updates — manage in Settings.", ThemeColors.WarningOrange);
            if (_activeView != "Installed Packages") RemoveGridRowById(id);
        }

        private const string FEEDBACK_URL =
            "https://docs.google.com/forms/d/e/1FAIpQLSeo-lrn9p7d1iRsUXW1JCWRhnNCeTpYmA9DSRbewbb5iHnbmA/viewform?usp=dialog";

        private void OpenFeedbackForm() => OpenUrl(FEEDBACK_URL);

        // Shell-executing a URL from an elevated process can fail when the default browser
        // handler isn't registered for the admin token; explorer.exe resolves it in the user's shell.
        private void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", url));
                }
                catch (Exception ex)
                {
                    AddLogEntry($"Could not open the link: {ex.Message}", ThemeColors.ErrorRed);
                    AddLogEntry($"Open it manually: {url}", ThemeColors.InfoBlue);
                }
            }
        }

        private async void BtnScanUpdates_Click(object sender, EventArgs e)
        {
            if (_activeView != "Dashboard" && _activeView != "Available Updates")
            {
                HighlightNavButton(navDashboard);
                NavigateTo("Dashboard", "Overview of your package management system");
            }

            await RestartScanAsync();
        }

        // Scans use their own token: switching tabs must not abort a scan in progress.
        private async Task RestartScanAsync()
        {
            var oldCts = _scanCts;
            _scanCts = new CancellationTokenSource();
            oldCts?.Cancel();
            oldCts?.Dispose();
            await ScanForUpdatesAsync(_scanCts.Token);
        }

        private void BtnRefresh_Click(object sender, EventArgs e) => RefreshGridDisplay();

        private async void BtnAction_Click(object sender, EventArgs e)
        {
            if (_cts != null)
            {
                _cts.Cancel();
                AddLogEntry("Cancelling — stopping winget and its installer…", ThemeColors.WarningOrange);
                SetActionEnabled(false);
                return;
            }

            if (_activeView == "Installed Packages")
                await ExecuteSelectedUninstallsAsync();
            else
                await ExecuteSelectedUpgradesAsync();
        }

        private void RefreshGridDisplay()
        {
            if (_allPackages.Count == 0)
            {
                AddLogEntry("No scan data — use Check Updates first.", ThemeColors.InfoBlue);
                return;
            }
            searchBox.Clear();
            if (_activeView == "Installed Packages") PopulateInstalledGrid(_allPackages);
            else PopulateGrid(_allPackages);
            AddLogEntry($"Display refreshed — {_allPackages.Count} package(s).", ThemeColors.InfoBlue);
        }

        private void PackagesGrid_CurrentCellDirtyStateChanged(object sender, EventArgs e)
        {
            if (packagesGrid.CurrentCell?.ColumnIndex == COL_SELECT)
                packagesGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        }

        private void PackagesGrid_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (e.ColumnIndex != COL_SELECT) return;
            UpdateActionButtonEnabled();
        }

        private void UpdateActionButtonEnabled()
        {
            if (_btnAction == null) return;
            bool anyChecked = packagesGrid.Rows
                .Cast<DataGridViewRow>()
                .Any(r => r.Cells[COL_SELECT].Value is true && r.Visible);
            SetActionEnabled(anyChecked);
        }

        private void WireNavButton(Guna2Button btn, string title, string subtitle)
        {
            btn.Click += (s, e) => { HighlightNavButton(btn); NavigateTo(title, subtitle); };
        }

        // ── Scan for updates ──────────────────────────────────────────────────

        private bool IsUpdatesView => _activeView == "Dashboard" || _activeView == "Available Updates";

        // Controls are locked for every scan/load/upgrade/uninstall; actions that run winget
        // themselves must not start alongside one of those.
        private bool IsIdle()
        {
            if (!_isBusy && btnCheckUpdates.Enabled) return true;
            AddLogEntry("Please wait — another operation is still running.", ThemeColors.WarningOrange);
            return false;
        }

        private async Task ScanForUpdatesAsync(CancellationToken ct = default)
        {
            long opId = ++_controlLockOpId;
            SetControlsEnabled(false);
            _updatePackages = new List<WingetPackage>();
            if (IsUpdatesView)
            {
                SetActionEnabled(false);
                packagesGrid.Rows.Clear();
                _allPackages = _updatePackages;
            }
            UpdateProgress(0);
            AddLogEntry("Scanning for available updates via winget…", ThemeColors.InfoBlue);

            try
            {
                var progress = new Progress<string>(line => AddLogEntry(line, ThemeColors.InfoBlue));
                var packages = await _service.GetAvailableUpdatesAsync(ct, progress);
                if (IsDisposed) return;

                _service.PendingAppRestartIds.IntersectWith(packages.Select(p => p.Id));
                foreach (var pkg in packages.Where(p => _service.PendingAppRestartIds.Contains(p.Id)))
                    pkg.CurrentStatus = PENDING_RESTART_STATUS;

                _updatePackages = packages;
                if (IsUpdatesView) _allPackages = packages;

                if (packages.Count == 0)
                {
                    AddLogEntry("All packages are up to date.", ThemeColors.SuccessGreen);
                }
                else
                {
                    AddLogEntry($"{packages.Count} update(s) available.", ThemeColors.SuccessGreen);
                    if (IsUpdatesView)
                    {
                        PopulateGrid(packages);
                        SetActionEnabled(true);
                    }
                }

                UpdateProgress(100);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AddLogEntry($"Scan failed: {ex.Message}", ThemeColors.ErrorRed);
            }
            finally
            {
                if (opId == _controlLockOpId) SetControlsEnabled(true);
            }
        }

        // ── App self-update ───────────────────────────────────────────────────

        // Not called in tray mode, so the dialog waits until the window is first opened normally.
        private async Task ShowWhatsNewIfUpdatedAsync()
        {
            var current  = UpdateService.CurrentVersion;
            var previous = LastRunVersion.Get();
            LastRunVersion.Set(current);
            if (previous == null || previous >= current) return;

            string notes;
            try { notes = await _updateService.GetReleaseNotesAsync(current); }
            catch { return; }
            if (string.IsNullOrWhiteSpace(notes) || IsDisposed) return;

            AddLogEntry($"Updated to Winget Manager v{current.ToString(3)}.", ThemeColors.SuccessGreen);
            ReleaseNotesDialog.Show(this, "What's new", $"Winget Manager updated to v{current.ToString(3)}",
                                    notes, null, "Close");
        }

        private async Task CheckForAppUpdateAsync(bool silent)
        {
            UpdateInfo info;
            try
            {
                info = await _updateService.CheckForUpdateAsync();
            }
            catch (Exception ex)
            {
                if (!silent) AddLogEntry($"Update check failed: {ex.Message}", ThemeColors.ErrorRed);
                return;
            }

            if (info == null)
            {
                if (!silent) AddLogEntry("You're running the latest version.", ThemeColors.SuccessGreen);
                return;
            }

            var choice = ReleaseNotesDialog.Show(this, "Update Available",
                $"Winget Manager {info.TagName} is available",
                "The app restarts automatically after updating.\n\n" +
                (string.IsNullOrWhiteSpace(info.Notes) ? "(No release notes provided.)" : info.Notes),
                "Update now", "Later");

            if (choice != DialogResult.Yes)
            {
                AddLogEntry($"Update {info.TagName} available — postponed.", ThemeColors.WarningOrange);
                return;
            }

            AddLogEntry($"Downloading update {info.TagName}…", ThemeColors.InfoBlue);
            SetControlsEnabled(false);
            // In tray mode FormClosing would just hide the window, and the swap script waits
            // for this process to exit before replacing the EXE.
            _allowExit = true;
            try
            {
                await _updateService.DownloadAndApplyUpdateAsync(info, new Progress<int>(UpdateProgress));
            }
            catch (Exception ex)
            {
                _allowExit = false;
                AddLogEntry($"Update failed: {ex.Message}", ThemeColors.ErrorRed);
                MessageBox.Show($"Update failed:\n\n{ex.Message}", "Update Error",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (!IsDisposed) SetControlsEnabled(true);
            }
        }

        // ── Load installed packages ───────────────────────────────────────────

        private async Task LoadInstalledPackagesAsync(CancellationToken ct = default)
        {
            string viewAtStart = _activeView;
            long opId = ++_controlLockOpId;

            SetControlsEnabled(false);
            SetActionEnabled(false);
            packagesGrid.Rows.Clear();
            _allPackages = new List<WingetPackage>();
            UpdateProgress(0);
            AddLogEntry("Loading installed packages via winget…", ThemeColors.InfoBlue);

            try
            {
                var packages = await _service.GetInstalledPackagesAsync(ct);
                if (IsDisposed) return;

                // User navigated away while scanning — abort to prevent column-mismatch exceptions.
                if (_activeView != viewAtStart) return;

                _allPackages = packages;

                if (_allPackages.Count == 0)
                {
                    AddLogEntry("No installed packages found.", ThemeColors.WarningOrange);
                }
                else
                {
                    PopulateInstalledGrid(_allPackages);
                    AddLogEntry($"{_allPackages.Count} installed package(s) found.", ThemeColors.SuccessGreen);
                }

                UpdateProgress(100);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AddLogEntry($"Load failed: {ex.Message}", ThemeColors.ErrorRed);
            }
            finally
            {
                if (opId == _controlLockOpId) SetControlsEnabled(true);
            }
        }

        // ── Grid population ───────────────────────────────────────────────────

        private void PopulateGrid(IEnumerable<WingetPackage> packages)
        {
            if (packagesGrid.InvokeRequired) { packagesGrid.Invoke(new Action(() => PopulateGrid(packages))); return; }

            packagesGrid.Rows.Clear();
            foreach (var pkg in packages)
            {
                var (back, fore)  = GetStatusColors(pkg.CurrentStatus);
                bool   isLocked   = !string.IsNullOrEmpty(pkg.Track);
                string trackText  = isLocked ? "🔒 Version-locked" : string.Empty;

                int idx = packagesGrid.Rows.Add(_isBusy && _busyTargetIds.Contains(pkg.Id), pkg.Name, pkg.Id,
                                                pkg.InstalledVersion, pkg.AvailableVersion,
                                                trackText, pkg.CurrentStatus);
                ApplyStatusCellStyle(idx, pkg.CurrentStatus, back, fore);
            }

            packagesGrid.Columns[COL_SELECT].HeaderText = "✓";
        }

        private void PopulateInstalledGrid(IEnumerable<WingetPackage> packages)
        {
            if (packagesGrid.InvokeRequired) { packagesGrid.Invoke(new Action(() => PopulateInstalledGrid(packages))); return; }

            packagesGrid.Rows.Clear();
            foreach (var pkg in packages)
            {
                int idx = packagesGrid.Rows.Add(_isBusy && _busyTargetIds.Contains(pkg.Id), pkg.Name, pkg.Id,
                                                pkg.InstalledVersion, pkg.Source);

                // Set immediately (not only in CellFormatting) so a row never scrolled
                // into view is still protected against "select all" ticking its checkbox.
                var checkCell = packagesGrid.Rows[idx].Cells[COL_SELECT] as DataGridViewCheckBoxCell;
                if (checkCell != null && pkg.Source == "Local Registry")
                    checkCell.ReadOnly = true;
            }

            packagesGrid.Columns[COL_SELECT].HeaderText = "✓";
        }

        // Colours are derived from each row's own Source cell on every paint, rather than
        // set once at Add time, so dimming survives column sort reordering the rows.
        private void PackagesGrid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (_activeView != "Installed Packages") return;
            if (e.RowIndex < 0 || e.RowIndex >= packagesGrid.Rows.Count) return;

            var row      = packagesGrid.Rows[e.RowIndex];
            bool isLocal = string.Equals(row.Cells[COL_SOURCE].Value?.ToString(), "Local Registry", StringComparison.Ordinal);
            if (!isLocal) return;

            if (e.ColumnIndex == COL_SELECT)
                e.CellStyle.BackColor = Color.FromArgb(40, 40, 40);
            e.CellStyle.ForeColor = e.ColumnIndex == COL_SELECT
                ? Color.FromArgb(70, 70, 70)
                : Color.FromArgb(90, 90, 90);
        }

        private void ApplyStatusCellStyle(int rowIndex, string text, Color back, Color fore)
        {
            if (packagesGrid.InvokeRequired)
            {
                packagesGrid.Invoke(new Action(() => ApplyStatusCellStyle(rowIndex, text, back, fore)));
                return;
            }
            if (!IsUpdatesView || rowIndex < 0 || rowIndex >= packagesGrid.Rows.Count) return;

            var cell             = packagesGrid.Rows[rowIndex].Cells[COL_STATUS];
            cell.Value           = text;
            cell.Style.BackColor = back;
            cell.Style.ForeColor = fore;
            cell.Style.Font      = StatusCellFont;
        }

        private void SetPackageStatus(int rowIndex, string packageId, string statusText, Color back, Color fore)
        {
            var pkg = _updatePackages.FirstOrDefault(p => p.Id == packageId);
            if (pkg != null) pkg.CurrentStatus = statusText;
            ApplyStatusCellStyle(rowIndex, statusText, back, fore);
        }

        private static (Color Back, Color Fore) GetStatusColors(string status)
        {
            if (status?.StartsWith("✓") == true) return (ThemeColors.SuccessGreen,  Color.Black);
            if (status?.StartsWith("✗") == true) return (ThemeColors.ErrorRed,       Color.White);
            if (status?.StartsWith("↻") == true) return (ThemeColors.WarningOrange, Color.Black);
            if (status?.Contains("Upgrading")    == true ||
                status?.Contains("Uninstalling") == true ||
                status?.Contains("⏳")           == true)
                                                  return (ThemeColors.WarningOrange, Color.Black);
            return (ThemeColors.ElectricBlue, Color.Black);
        }

        private void PackagesGrid_HeaderClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.ColumnIndex != COL_SELECT || packagesGrid.ReadOnly) return;
            if (packagesGrid.Rows.Count == 0) return;

            bool allChecked = packagesGrid.Rows
                .Cast<DataGridViewRow>()
                .Where(r => r.Visible && !r.Cells[COL_SELECT].ReadOnly && !IsVersionLockedRow(r))
                .All(r => r.Cells[COL_SELECT].Value is true);

            bool newState = !allChecked;
            foreach (DataGridViewRow row in packagesGrid.Rows)
            {
                if (row.Visible && !row.Cells[COL_SELECT].ReadOnly && !IsVersionLockedRow(row))
                    row.Cells[COL_SELECT].Value = newState;
            }

            packagesGrid.Columns[COL_SELECT].HeaderText = newState ? "■" : "✓";
            packagesGrid.RefreshEdit();
            UpdateActionButtonEnabled();
        }

        // Version-locked packages (e.g. Node's LTS line) are left out of "Select All" so a
        // bulk upgrade doesn't silently bump a track the user pinned to — they can still be
        // ticked individually. Only the Updates view has a Track column to check.
        private bool IsVersionLockedRow(DataGridViewRow row) =>
            IsUpdatesView &&
            !string.IsNullOrEmpty(row.Cells[COL_TRACK].Value?.ToString());

        // ── Search / filter ───────────────────────────────────────────────────

        private void SearchBox_TextChanged(object sender, EventArgs e)
        {
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void SearchDebounce_Tick(object sender, EventArgs e)
        {
            _searchDebounce.Stop();
            ApplySearchFilter();
        }

        private void ApplySearchFilter()
        {
            if (packagesGrid.InvokeRequired) { packagesGrid.Invoke(new Action(ApplySearchFilter)); return; }

            string term = searchBox.Text.Trim().ToLowerInvariant();
            packagesGrid.CurrentCell = null;

            foreach (DataGridViewRow row in packagesGrid.Rows)
            {
                if (string.IsNullOrEmpty(term)) { row.Visible = true; continue; }
                string name = row.Cells[COL_NAME].Value?.ToString()?.ToLowerInvariant() ?? string.Empty;
                string id   = row.Cells[COL_ID].Value?.ToString()?.ToLowerInvariant()   ?? string.Empty;
                row.Visible = name.Contains(term) || id.Contains(term);
            }

            UpdateActionButtonEnabled();
        }

        // ── Upgrade selected packages ─────────────────────────────────────────

        private async Task ExecuteSelectedUpgradesAsync()
        {
            var targets = GetSelectedTargets();
            if (targets.Count == 0)
            {
                MessageBox.Show(
                    "No packages selected.\n\nTick the ✓ column for each package to upgrade.",
                    "Nothing Selected", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _cts     = new CancellationTokenSource();
            _isBusy  = true;
            _busyTargetIds = new HashSet<string>(targets.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
            var token = _cts.Token;

            _currentLogFilePath = _updateLogFilePath;
            _service.ResetRebootFlag();
            SetControlsEnabled(false);
            ConfigureActionButtonForView(_activeView);
            SetActionEnabled(false);
            UpdateProgress(0);
            AddLogEntry($"Starting upgrade for {targets.Count} package(s)…", ThemeColors.InfoBlue);

            int  succeeded      = 0;
            int  failed         = 0;
            bool wasCancelled   = false;
            bool capCutUpgraded = false;

            try
            {
                foreach (var pkg in targets)
                {
                    if (token.IsCancellationRequested) { wasCancelled = true; break; }

                    int rowIdx = FindRowIndexById(pkg.Id);
                    if (rowIdx >= 0)
                        SetPackageStatus(rowIdx, pkg.Id, "⏳ Upgrading…", ThemeColors.WarningOrange, Color.Black);

                    AddLogEntry($"→ {pkg.Name}  [{pkg.Id}]", ThemeColors.InfoBlue);

                    bool ok = await _service.UpgradePackageAsync(pkg.Id, pkg.Source, pkg.InstalledVersion, token, new Progress<string>(AppendRawLog), pkg.IsNewInstall);

                    if (token.IsCancellationRequested) { wasCancelled = true; break; }

                    rowIdx = FindRowIndexById(pkg.Id);
                    if (ok)
                    {
                        succeeded++;
                        FailedUpgrades.Remove(pkg.Id);
                        if (_service.PendingAppRestartIds.Contains(pkg.Id))
                        {
                            if (rowIdx >= 0)
                                SetPackageStatus(rowIdx, pkg.Id, PENDING_RESTART_STATUS, ThemeColors.WarningOrange, Color.Black);
                            AddLogEntry($"✓ {pkg.Name} — staged. Close {pkg.Name} completely to finish the upgrade.", ThemeColors.WarningOrange);
                        }
                        else
                        {
                            if (rowIdx >= 0)
                                SetPackageStatus(rowIdx, pkg.Id, "✓ Done", ThemeColors.SuccessGreen, Color.Black);
                            AddLogEntry($"✓ {pkg.Name} — upgraded successfully.", ThemeColors.SuccessGreen);
                            capCutUpgraded |= CapCutCleanup.IsCapCut(pkg.Id);
                        }
                    }
                    else
                    {
                        failed++;
                        FailedUpgrades.Add(pkg);
                        if (rowIdx >= 0)
                            SetPackageStatus(rowIdx, pkg.Id, "✗ Failed", ThemeColors.ErrorRed, Color.White);
                        AddLogEntry($"✗ {pkg.Name} — upgrade failed.", ThemeColors.ErrorRed);
                    }

                    UpdateProgress((int)((succeeded + failed) / (double)targets.Count * 100));
                }
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
            }
            finally
            {
                _isBusy = false;
                _cts.Dispose();
                _cts = null;
            }

            if (_exitAfterCancel) { _allowExit = true; Close(); return; }
            ConfigureActionButtonForView(_activeView);

            if (succeeded > 0)
            {
                foreach (var (oldPath, newPath) in await Task.Run(() => PathRepair.RepairUserPath()))
                    AddLogEntry($"PATH repaired: {oldPath} → {newPath}", ThemeColors.WarningOrange);
            }

            if (capCutUpgraded && !IsDisposed)
                LogCapCutCleanup(await Task.Run(() => CapCutCleanup.RemoveOldVersions()));

            if (_service.RebootRequired && !IsDisposed)
                AddLogEntry("⚠ A restart is required to finish installing one or more packages.", ThemeColors.WarningOrange);

            FinishBulkOperation("upgrade", succeeded, failed, wasCancelled, targets.Count);

            if (!wasCancelled && succeeded > 0 && !IsDisposed)
                await RestartScanAsync();
        }

        private void LogCapCutCleanup(CapCutCleanup.Result r)
        {
            if (r.SkipReason != null)
            {
                AddLogEntry($"CapCut cleanup skipped: {r.SkipReason}.", ThemeColors.WarningOrange);
                return;
            }
            foreach (var (name, mb) in r.Deleted)
                AddLogEntry($"CapCut: removed old version {name} ({mb:0.#} MB).", ThemeColors.SuccessGreen);
            foreach (var (name, error) in r.Failed)
                AddLogEntry($"CapCut: could not remove {name} — {error}", ThemeColors.WarningOrange);
            if (r.Deleted.Count > 0)
                AddLogEntry($"CapCut cleanup freed {r.FreedMB:0.#} MB.", ThemeColors.SuccessGreen);
        }

        // ── Uninstall selected packages ───────────────────────────────────────

        private async Task ExecuteSelectedUninstallsAsync()
        {
            var targets = GetSelectedTargets();
            if (targets.Count == 0)
            {
                MessageBox.Show(
                    "No packages selected.\n\nTick the ✓ column for each package to uninstall.",
                    "Nothing Selected", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var confirm = MessageBox.Show(
                $"You are about to uninstall {targets.Count} package(s):\n\n" +
                string.Join("\n", targets.Select(t => $"  • {t.Name}")) +
                "\n\nThis action cannot be undone. Continue?",
                "Confirm Uninstall",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (confirm != DialogResult.Yes) return;

            _cts    = new CancellationTokenSource();
            _isBusy = true;
            _busyTargetIds = new HashSet<string>(targets.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
            var token = _cts.Token;

            _currentLogFilePath = _uninstallLogFilePath;
            SetControlsEnabled(false);
            ConfigureActionButtonForView(_activeView);
            SetActionEnabled(false);
            UpdateProgress(0);
            AddLogEntry($"Starting uninstall for {targets.Count} package(s)…", ThemeColors.WarningOrange);

            int  succeeded    = 0;
            int  failed       = 0;
            bool wasCancelled = false;

            try
            {
                foreach (var pkg in targets)
                {
                    if (token.IsCancellationRequested) { wasCancelled = true; break; }

                    int rowIdx = FindRowIndexById(pkg.Id);
                    if (rowIdx >= 0)
                        SetInstalledRowStatus(rowIdx, "⏳ Uninstalling…", ThemeColors.WarningOrange, Color.Black);

                    AddLogEntry($"→ Uninstalling {pkg.Name}  [{pkg.Id}]", ThemeColors.WarningOrange);

                    bool ok = await _service.UninstallPackageAsync(pkg.Id, pkg.InstalledVersion, token, new Progress<string>(AppendRawLog));

                    if (token.IsCancellationRequested) { wasCancelled = true; break; }

                    rowIdx = FindRowIndexById(pkg.Id);
                    if (ok)
                    {
                        succeeded++;
                        RemoveGridRowById(pkg.Id);   // removes from grid + _allPackages on the UI thread
                        AddLogEntry($"✓ {pkg.Name} — uninstalled successfully.", ThemeColors.SuccessGreen);
                    }
                    else
                    {
                        failed++;
                        if (rowIdx >= 0)
                            SetInstalledRowStatus(rowIdx, "✗ Failed", ThemeColors.ErrorRed, Color.White);
                        AddLogEntry($"✗ {pkg.Name} — uninstall failed.", ThemeColors.ErrorRed);
                    }

                    UpdateProgress((int)((succeeded + failed) / (double)targets.Count * 100));
                }
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
            }
            finally
            {
                _isBusy = false;
                _cts.Dispose();
                _cts = null;
            }

            if (_exitAfterCancel) { _allowExit = true; Close(); return; }
            ConfigureActionButtonForView(_activeView);

            FinishBulkOperation("uninstall", succeeded, failed, wasCancelled, targets.Count);
            _currentLogFilePath = _updateLogFilePath;
        }

        // ── Shared bulk-operation helpers ─────────────────────────────────────

        private List<WingetPackage> GetSelectedTargets()
        {
            var selectedIds = new HashSet<string>(
                packagesGrid.Rows
                    .Cast<DataGridViewRow>()
                    .Where(r => r.Cells[COL_SELECT].Value is true && !r.Cells[COL_SELECT].ReadOnly)
                    .Select(r => r.Cells[COL_ID].Value?.ToString() ?? string.Empty)
                    .Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);

            return _allPackages.Where(p => selectedIds.Contains(p.Id)).ToList();
        }

        private void FinishBulkOperation(string verb, int succeeded, int failed,
                                          bool wasCancelled, int total)
        {
            if (IsDisposed) return;

            if (wasCancelled)
            {
                AddLogEntry($"{char.ToUpper(verb[0])}{verb.Substring(1)} cancelled by user.", ThemeColors.WarningOrange);
                SetControlsEnabled(true);
                SetActionEnabled(_allPackages.Count > 0);
                return;
            }

            AddLogEntry($"Session complete — {succeeded}/{total} succeeded, {failed}/{total} failed.",
                        ThemeColors.SuccessGreen);

            SetControlsEnabled(true);
            SetActionEnabled(_allPackages.Any(
                p => p.CurrentStatus.StartsWith("⬆") || p.CurrentStatus.Contains("Failed")));

            string summary = failed == 0
                ? $"All {total} package(s) {verb}ed successfully."
                : $"{succeeded} of {total} package(s) {verb}ed successfully.\n" +
                  $"{failed} package(s) failed — please review the Log Output for details.";

            MessageBox.Show(summary, $"{char.ToUpper(verb[0])}{verb.Substring(1)} Session Complete",
                MessageBoxButtons.OK,
                failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

            string logPath = string.Equals(verb, "uninstall", StringComparison.OrdinalIgnoreCase)
                ? _uninstallLogFilePath : _updateLogFilePath;
            if (failed > 0 && File.Exists(logPath))
            {
                // No app may be associated with the log's extension — never let that crash the app.
                try { Process.Start(new ProcessStartInfo(logPath) { UseShellExecute = true }); }
                catch
                {
                    try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{logPath}\"")); }
                    catch { AddLogEntry($"Log file: {logPath}", ThemeColors.InfoBlue); }
                }
            }
        }

        // Called via Progress<string> — always marshalled through BeginInvoke.
        private void AppendRawLog(string line)
        {
            if (!logOutput.IsHandleCreated || logOutput.IsDisposed) return;
            string formatted = $"[{DateTime.Now:HH:mm:ss}]    {line}";
            // File I/O is synchronous and must not block the UI message pump.
            string logPath = _currentLogFilePath;
            Task.Run(() => WriteToLogFile(formatted, logPath));
            logOutput.BeginInvoke(new Action(() =>
            {
                if (logOutput.IsDisposed) return;
                logOutput.SelectionStart  = logOutput.TextLength;
                logOutput.SelectionLength = 0;
                logOutput.SelectionColor  = ThemeColors.SecondaryText;
                logOutput.AppendText(formatted + Environment.NewLine);
                logOutput.SelectionStart = logOutput.TextLength;
                logOutput.ScrollToCaret();
                TrimLogBuffer();
            }));
        }

        // Iterates ALL rows (including hidden ones) so an active search filter
        // does not cause IndexOutOfRangeException during a mid-flight operation.
        private int FindRowIndexById(string packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return -1;
            foreach (DataGridViewRow row in packagesGrid.Rows)
            {
                if (string.Equals(row.Cells[COL_ID].Value?.ToString(), packageId,
                        StringComparison.OrdinalIgnoreCase))
                    return row.Index;
            }
            return -1;
        }

        private void RemoveGridRowById(string packageId)
        {
            if (packagesGrid.InvokeRequired)
            {
                packagesGrid.Invoke(new Action(() => RemoveGridRowById(packageId)));
                return;
            }
            // Both mutations run on the UI thread so _allPackages and the grid stay in sync.
            int idx = _activeView == "Installed Packages" ? FindRowIndexById(packageId) : -1;
            if (idx >= 0) packagesGrid.Rows.RemoveAt(idx);

            var match = _allPackages.FirstOrDefault(p =>
                string.Equals(p.Id, packageId, StringComparison.OrdinalIgnoreCase));
            if (match != null) { _allPackages.Remove(match); _updatePackages.Remove(match); }

            UpdateActionButtonEnabled();
        }

        private void SetInstalledRowStatus(int rowIndex, string text, Color back, Color fore)
        {
            if (packagesGrid.InvokeRequired)
            {
                packagesGrid.Invoke(new Action(() => SetInstalledRowStatus(rowIndex, text, back, fore)));
                return;
            }
            if (_activeView != "Installed Packages" || rowIndex < 0 || rowIndex >= packagesGrid.Rows.Count) return;

            // In installed view, COL_SOURCE (slot 4) holds source — write a transient status there.
            var cell             = packagesGrid.Rows[rowIndex].Cells[COL_SOURCE];
            cell.Value           = text;
            cell.Style.BackColor = back;
            cell.Style.ForeColor = fore;
            cell.Style.Font      = StatusCellFont;
        }

        // ── UI-state helpers ──────────────────────────────────────────────────

        private void SetControlsEnabled(bool enabled)
        {
            if (IsDisposed) return;
            if (this.InvokeRequired) { this.Invoke(new Action(() => SetControlsEnabled(enabled))); return; }
            // A view load started by tab switching must not unlock controls mid upgrade/uninstall.
            if (enabled && _isBusy) return;
            btnCheckUpdates.Enabled = enabled;
            btnRefresh.Enabled      = enabled;
            searchBox.Enabled       = enabled;
            // ReadOnly rather than Enabled: a disabled grid cannot be scrolled while an operation runs.
            packagesGrid.ReadOnly   = !enabled;

            // Every long-running operation (scan, load, upgrade, uninstall) brackets itself
            // with SetControlsEnabled(false)/(true) — one place to drive the elapsed clock.
            if (!enabled)
            {
                if (!_elapsedTimer.Enabled)
                {
                    _elapsedStartedAt = DateTime.Now;
                    lblElapsed.Text   = "00:00";
                    _elapsedTimer.Start();
                }
            }
            else
            {
                _elapsedTimer.Stop();
            }
        }

        private void ElapsedTimer_Tick(object sender, EventArgs e)
        {
            var elapsed = DateTime.Now - _elapsedStartedAt;
            lblElapsed.Text = elapsed.TotalHours >= 1
                ? elapsed.ToString(@"hh\:mm\:ss")
                : elapsed.ToString(@"mm\:ss");
        }

        private void SetActionEnabled(bool enabled)
        {
            if (_btnAction == null || _btnAction.IsDisposed) return;
            if (_btnAction.InvokeRequired) { _btnAction.Invoke(new Action(() => SetActionEnabled(enabled))); return; }
            // While an upgrade/uninstall runs the button is its Cancel button; otherwise switching tabs
            // mid-operation (which rebuilds the grid) must not unlock it.
            _btnAction.Enabled = _cts != null ? !_cts.IsCancellationRequested : enabled && !_isBusy;
        }

        private void ConfigureActionButtonForView(string view)
        {
            if (_btnAction == null) return;
            if (_cts != null)
            {
                _btnAction.Text      = "⏹  Cancel";
                _btnAction.FillColor = ThemeColors.WarningOrange;
                _btnAction.ForeColor = Color.Black;
            }
            else if (view == "Installed Packages")
            {
                _btnAction.Text      = "🗑  Uninstall Selected";
                _btnAction.FillColor = ThemeColors.ErrorRed;
                _btnAction.ForeColor = Color.White;
            }
            else
            {
                _btnAction.Text      = "⬆  Upgrade Selected";
                _btnAction.FillColor = ThemeColors.ElectricBlue;
                _btnAction.ForeColor = Color.Black;
            }
        }

        private void EnableGridDoubleBuffering(DataGridView dgv)
        {
            typeof(DataGridView)
                .GetProperty("DoubleBuffered",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(dgv, true, null);
        }

        // ── Theme ─────────────────────────────────────────────────────────────

        public void ApplyTheme(Control parent)
        {
            foreach (Control ctrl in parent.Controls)
            {
                ApplyControlTheme(ctrl);
                if (ctrl.HasChildren) ApplyTheme(ctrl);
            }
        }

        private void ApplyControlTheme(Control ctrl)
        {
            if (ctrl is Guna2Panel panel)
            {
                panel.BorderColor  = ThemeColors.BorderGray;
                panel.BorderRadius = ThemeConstants.CornerLarge;
            }
            else if (ctrl is Guna2DataGridView grid)
            {
                grid.BackgroundColor = ThemeColors.DeepCharcoal;
                grid.GridColor       = ThemeColors.BorderGray;
            }
            else if (ctrl is RichTextBox richTextBox)
            {
                richTextBox.BackColor = ThemeColors.DarkerBackground;
                richTextBox.ForeColor = ThemeColors.TerminalGreen;
            }
            else if (ctrl is Guna2TextBox textBox)
            {
                textBox.BackColor = ThemeColors.DarkCharcoal;
                textBox.ForeColor = ThemeColors.SecondaryText;
                textBox.FocusedState.BorderColor = ThemeColors.ElectricBlue;
                textBox.HoverState.BorderColor   = ThemeColors.ElectricBlue;
            }
            else if (ctrl is Label lbl)
            {
                lbl.BackColor = Color.Transparent;
                lbl.ForeColor = ThemeColors.SecondaryText;
            }
        }

        // ── Navigation ────────────────────────────────────────────────────────

        private void NavigateTo(string title, string subtitle)
        {
            lblTitle.Text    = title;
            lblSubtitle.Text = subtitle;
            _activeView      = title;
            AddLogEntry($"→ {title}", ThemeColors.InfoBlue);

            // Abort any background load still running for the previous view.
            _viewLoadCts?.Cancel();
            _viewLoadCts?.Dispose();
            _viewLoadCts = null;

            if (title == "Logs")
            {
                SwitchToLogsView();
                return;
            }

            if (title == "Settings")
            {
                SwitchToSettingsView();
                return;
            }

            SwitchToGridView();
            ConfigureActionButtonForView(title);

            if (title == "Installed Packages")
            {
                InitializeInstalledGrid();
                SetActionEnabled(false);
                _viewLoadCts = new CancellationTokenSource();
                _ = LoadInstalledPackagesAsync(_viewLoadCts.Token);
            }
            else if (title == "Available Updates" || title == "Dashboard")
            {
                InitializeUpdatesGrid();
                _allPackages = _updatePackages;
                if (_allPackages.Count > 0)
                {
                    PopulateGrid(_allPackages);
                    if (!string.IsNullOrWhiteSpace(searchBox.Text)) ApplySearchFilter();
                }
                SetActionEnabled(_allPackages.Any(
                    p => p.CurrentStatus.StartsWith("⬆") || p.CurrentStatus.Contains("Failed")));
            }
        }

        private void SwitchToLogsView()
        {
            if (_settingsPanel != null)
            {
                mainContentPanel.Controls.Remove(_settingsPanel);
                _settingsPanel.Dispose();
                _settingsPanel = null;
            }
            searchBox.Visible         = false;
            packagesGrid.Visible      = false;
            lblProgressLabel.Visible  = false;
            lblElapsed.Visible        = false;
            updateProgressBar.Visible = false;
            overallProgress.Visible   = false;
            if (_btnAction != null) _btnAction.Visible = false;

            lblLogOutput.Location = new Point(12, 80);
            logOutput.Anchor      = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            logOutput.Location    = new Point(12, 105);
            logOutput.Size        = new Size(
                mainContentPanel.ClientSize.Width  - 24,
                mainContentPanel.ClientSize.Height - 105 - 12);
        }

        private void SwitchToGridView()
        {
            if (_settingsPanel != null)
            {
                mainContentPanel.Controls.Remove(_settingsPanel);
                _settingsPanel.Dispose();
                _settingsPanel = null;
            }
            searchBox.Visible         = true;
            packagesGrid.Visible      = true;
            lblProgressLabel.Visible  = true;
            lblElapsed.Visible        = true;
            updateProgressBar.Visible = true;
            overallProgress.Visible   = true;
            if (_btnAction != null) _btnAction.Visible = true;

            lblLogOutput.Location = new Point(12, 454);
            logOutput.Anchor      = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            logOutput.Location    = new Point(12, 472);
            logOutput.Size        = new Size(mainContentPanel.ClientSize.Width - 24, 104);
        }

        private void SwitchToSettingsView()
        {
            searchBox.Visible         = false;
            packagesGrid.Visible      = false;
            lblProgressLabel.Visible  = false;
            lblElapsed.Visible        = false;
            updateProgressBar.Visible = false;
            overallProgress.Visible   = false;
            if (_btnAction != null) _btnAction.Visible = false;

            lblLogOutput.Location = new Point(12, 454);
            logOutput.Anchor      = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            logOutput.Location    = new Point(12, 472);
            logOutput.Size        = new Size(mainContentPanel.ClientSize.Width - 24, 104);

            if (_settingsPanel == null) BuildSettingsPanel();
            _settingsPanel.Size    = new Size(mainContentPanel.ClientSize.Width - 24, 370);
            _settingsPanel.Visible = true;
        }

        private void BuildSettingsPanel()
        {
            _settingsPanel = new Panel
            {
                Location  = new Point(12, 80),
                BackColor = Color.Transparent,
                Anchor    = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            int y = 0;

            _settingsPanel.Controls.Add(new Label
            {
                Text      = "Upgrade Options",
                Font      = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = ThemeColors.PrimaryText,
                BackColor = Color.Transparent,
                AutoSize  = true,
                Location  = new Point(0, y)
            });
            y += 28;

            _settingsPanel.Controls.Add(new Label
            {
                BackColor = Color.FromArgb(50, 50, 50),
                Location  = new Point(0, y),
                Size      = new Size(540, 1)
            });
            y += 12;

            var chkSilent = BuildCheckBox(
                "Silent mode  (--silent) — suppress installer UI during upgrades",
                AppSettings.SilentMode, y);
            chkSilent.CheckedChanged += (s, e) => AppSettings.SilentMode = chkSilent.Checked;
            _settingsPanel.Controls.Add(chkSilent);
            y += 34;

            var chkForce = BuildCheckBox(
                "Force install  (--force) — override version locks and pre-checks",
                AppSettings.ForceInstall, y);
            chkForce.CheckedChanged += (s, e) => AppSettings.ForceInstall = chkForce.Checked;
            _settingsPanel.Controls.Add(chkForce);
            y += 34;

            var chkAgreements = BuildCheckBox(
                "Accept agreements automatically  (--accept-package-agreements  --accept-source-agreements)",
                AppSettings.AcceptAgreements, y);
            chkAgreements.CheckedChanged += (s, e) => AppSettings.AcceptAgreements = chkAgreements.Checked;
            _settingsPanel.Controls.Add(chkAgreements);
            y += 34;

            var chkBeta = BuildCheckBox(
                "Include beta/pre-release versions  (Beta, Dev, Canary, Nightly, Insider, Alpha, Preview channels)",
                AppSettings.IncludeBetaVersions, y);
            chkBeta.CheckedChanged += (s, e) => AppSettings.IncludeBetaVersions = chkBeta.Checked;
            _settingsPanel.Controls.Add(chkBeta);
            y += 34;

            var chkStartup = BuildCheckBox(
                "Start with Windows  (runs in the system tray and checks for updates silently)",
                StartupManager.IsEnabled(), y);
            chkStartup.CheckedChanged += (s, e) =>
            {
                if (chkStartup.Checked) StartupManager.Enable();
                else StartupManager.Disable();
            };
            _settingsPanel.Controls.Add(chkStartup);
            y += 50;

            _settingsPanel.Controls.Add(new Label
            {
                Text      = "Maintenance",
                Font      = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = ThemeColors.PrimaryText,
                BackColor = Color.Transparent,
                AutoSize  = true,
                Location  = new Point(0, y)
            });
            y += 28;

            _settingsPanel.Controls.Add(new Label
            {
                BackColor = Color.FromArgb(50, 50, 50),
                Location  = new Point(0, y),
                Size      = new Size(540, 1)
            });
            y += 12;

            var btnResetCache = BuildSettingsButton("🔄  Reset Winget Cache", new Point(0, y));
            btnResetCache.Click += async (s, e) =>
            {
                if (!IsIdle()) return;
                btnResetCache.Enabled = false;
                _isBusy = true;
                SetControlsEnabled(false);
                AddLogEntry("Resetting winget sources…", ThemeColors.WarningOrange);
                try
                {
                    bool ok = await _service.ResetSourcesAsync(CancellationToken.None, new Progress<string>(AppendRawLog));
                    AddLogEntry(ok ? "✓ Sources reset successfully." : "✗ Source reset failed.",
                                ok ? ThemeColors.SuccessGreen : ThemeColors.ErrorRed);
                }
                finally
                {
                    _isBusy = false;
                    SetControlsEnabled(true);
                    if (!btnResetCache.IsDisposed) btnResetCache.Enabled = true;
                }
            };
            _settingsPanel.Controls.Add(btnResetCache);

            var btnCheckAppUpdate = BuildSettingsButton("⬆️  Check for App Updates", new Point(232, y));
            btnCheckAppUpdate.Click += async (s, e) =>
            {
                if (!IsIdle()) return;
                btnCheckAppUpdate.Enabled = false;
                AddLogEntry("Checking for app updates…", ThemeColors.InfoBlue);
                await CheckForAppUpdateAsync(silent: false);
                if (!IsDisposed) btnCheckAppUpdate.Enabled = true;
            };
            _settingsPanel.Controls.Add(btnCheckAppUpdate);
            y += 42;

            var btnClearLog = BuildSettingsButton("🧹  Clear Log History", new Point(0, y));
            btnClearLog.Click += (s, e) =>
            {
                try
                {
                    lock (_logFileLock)
                    {
                        if (File.Exists(_updateLogFilePath))    File.Delete(_updateLogFilePath);
                        if (File.Exists(_uninstallLogFilePath)) File.Delete(_uninstallLogFilePath);
                    }
                }
                catch (Exception ex)
                {
                    AddLogEntry($"Could not delete the log file (is it open elsewhere?): {ex.Message}", ThemeColors.ErrorRed);
                    return;
                }
                // ReadOnly is briefly lifted — same pattern as TrimLogBuffer.
                logOutput.ReadOnly = false;
                logOutput.Clear();
                logOutput.ReadOnly = true;
                AddLogEntry("Log history cleared.", ThemeColors.InfoBlue);
            };
            _settingsPanel.Controls.Add(btnClearLog);

            var btnDonate = BuildSettingsButton("💖  Support the Developer", new Point(232, y));
            btnDonate.Click += (s, e) =>
            {
                using (var donateForm = new frmDonate())
                    donateForm.ShowDialog(this);
            };
            _settingsPanel.Controls.Add(btnDonate);
            y += 42;

            var btnOpenUpdateLog = BuildSettingsButton("📄  Open Update Log", new Point(0, y));
            btnOpenUpdateLog.Click += (s, e) => OpenLogFile(_updateLogFilePath);
            _settingsPanel.Controls.Add(btnOpenUpdateLog);

            var btnOpenUninstallLog = BuildSettingsButton("📄  Open Uninstall Log", new Point(232, y));
            btnOpenUninstallLog.Click += (s, e) => OpenLogFile(_uninstallLogFilePath);
            _settingsPanel.Controls.Add(btnOpenUninstallLog);
            y += 50;

            _settingsPanel.Controls.Add(new Label
            {
                Text      = "Excluded Apps",
                Font      = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = ThemeColors.PrimaryText,
                BackColor = Color.Transparent,
                AutoSize  = true,
                Location  = new Point(0, y)
            });
            y += 28;

            _settingsPanel.Controls.Add(new Label
            {
                BackColor = Color.FromArgb(50, 50, 50),
                Location  = new Point(0, y),
                Size      = new Size(540, 1)
            });
            y += 12;

            var lstExcluded = new ListBox
            {
                Location      = new Point(0, y),
                Size          = new Size(452, 110),
                BackColor     = ThemeColors.DarkCharcoal,
                ForeColor     = ThemeColors.SecondaryText,
                BorderStyle   = BorderStyle.FixedSingle,
                SelectionMode = SelectionMode.MultiExtended
            };
            Action reloadExcluded = () =>
            {
                lstExcluded.Items.Clear();
                foreach (var id in ExcludedPackages.All()) lstExcluded.Items.Add(id);
            };
            reloadExcluded();
            _settingsPanel.Controls.Add(lstExcluded);

            var btnRemoveExcluded = BuildSettingsButton("Remove", new Point(464, y));
            btnRemoveExcluded.Size = new Size(76, 34);
            btnRemoveExcluded.Click += (s, e) =>
            {
                foreach (var id in lstExcluded.SelectedItems.Cast<string>().ToList())
                {
                    ExcludedPackages.Remove(id);
                    AddLogEntry($"{id} removed from exclusions — run Check Updates to include it again.", ThemeColors.InfoBlue);
                }
                reloadExcluded();
            };
            _settingsPanel.Controls.Add(btnRemoveExcluded);
            y += 120;

            var txtExcludeId = new TextBox
            {
                Location  = new Point(0, y + 5),
                Size      = new Size(452, 23),
                BackColor = ThemeColors.DarkCharcoal,
                ForeColor = ThemeColors.SecondaryText
            };
            _settingsPanel.Controls.Add(txtExcludeId);

            var btnAddExcluded = BuildSettingsButton("Add", new Point(464, y));
            btnAddExcluded.Size = new Size(76, 34);
            btnAddExcluded.Click += (s, e) =>
            {
                string id = txtExcludeId.Text.Trim();
                if (!ExcludedPackages.Add(id)) return;
                txtExcludeId.Clear();
                reloadExcluded();
                AddLogEntry($"{id} excluded from updates.", ThemeColors.WarningOrange);
            };
            _settingsPanel.Controls.Add(btnAddExcluded);

            _settingsPanel.AutoScroll = true;

            mainContentPanel.Controls.Add(_settingsPanel);
        }

        private static Guna2CheckBox BuildCheckBox(string text, bool initialValue, int y)
        {
            var chk = new Guna2CheckBox
            {
                Text      = text,
                ForeColor = ThemeColors.SecondaryText,
                Font      = new Font("Segoe UI", 9.5F),
                Checked   = initialValue,
                AutoSize  = true,
                Location  = new Point(0, y)
            };
            chk.CheckedState.FillColor     = ThemeColors.ElectricBlue;
            chk.CheckedState.BorderColor   = ThemeColors.ElectricBlue;
            chk.UncheckedState.BorderColor = Color.FromArgb(80, 80, 80);
            return chk;
        }

        private static Guna2Button BuildSettingsButton(string text, Point location)
        {
            var btn = new Guna2Button
            {
                Text            = text,
                FillColor       = ThemeColors.DarkCharcoal,
                ForeColor       = ThemeColors.SecondaryText,
                BorderColor     = Color.FromArgb(60, 60, 60),
                BorderThickness = 1,
                BorderRadius    = ThemeConstants.CornerMedium,
                Font            = new Font("Segoe UI", 9F),
                Size            = new Size(220, 34),
                Location        = location
            };
            btn.DisabledState.FillColor = Color.FromArgb(48, 48, 48);
            btn.DisabledState.ForeColor = Color.FromArgb(90, 90, 90);
            return btn;
        }

        private void HighlightNavButton(Guna2Button active)
        {
            foreach (var btn in new[] { navDashboard, navInstalled, navUpdates, navSettings, navLogs })
            {
                btn.FillColor = Color.Transparent;
                btn.ForeColor = btn == navLogs ? Color.FromArgb(80, 140, 255) : ThemeColors.SecondaryText;
            }
            if (active != navLogs)
            {
                active.FillColor = ThemeColors.HoverBlue;
                active.ForeColor = ThemeColors.ElectricBlue;
            }
        }

        // ── Sidebar ───────────────────────────────────────────────────────────

        private void CollapseSidebar()
        {
            _sidebarCollapsed  = true;
            sidebarPanel.Width = SIDEBAR_COLLAPSED;

            foreach (var btn in new[] { navDashboard, navInstalled, navUpdates, navSettings, navLogs })
            {
                int sp = btn.Text.IndexOf(' ');
                btn.Text = sp > 0 ? btn.Text.Substring(0, sp) : btn.Text;
                btn.Size = new Size(SIDEBAR_COLLAPSED - ThemeConstants.Spacing8,
                                    ThemeConstants.DataGridRowHeight);
            }
        }

        private void ExpandSidebar()
        {
            _sidebarCollapsed  = false;
            sidebarPanel.Width = SIDEBAR_EXPANDED;

            var labels = new[]
            {
                ("📊  Dashboard", navDashboard),
                ("📦  Installed", navInstalled),
                ("⬆️  Updates",   navUpdates),
                ("⚙️  Settings",  navSettings),
                ("🐛  Errors Report", navLogs)
            };

            foreach (var (text, btn) in labels)
            {
                btn.Text = text;
                btn.Size = new Size(SIDEBAR_EXPANDED - ThemeConstants.Spacing16,
                                    ThemeConstants.DataGridRowHeight);
            }
        }

        // ── Log & progress ────────────────────────────────────────────────────

        private void TrimLogBuffer()
        {
            if (logOutput.IsDisposed || !logOutput.IsHandleCreated) return;
            if (logOutput.Lines.Length <= LOG_MAX_LINES) return;

            int linesToRemove = logOutput.Lines.Length - LOG_KEEP_LINES;
            int charIndex     = logOutput.GetFirstCharIndexFromLine(linesToRemove);
            if (charIndex <= 0) return;

            // ReadOnly is briefly lifted to delete old lines while preserving RTF colour data.
            logOutput.ReadOnly = false;
            logOutput.Select(0, charIndex);
            logOutput.SelectedText = string.Empty;
            logOutput.ReadOnly = true;

            logOutput.SelectionStart = logOutput.TextLength;
            logOutput.ScrollToCaret();
        }

        private void OpenLogFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    AddLogEntry("No log file yet — nothing has been written this run.", ThemeColors.InfoBlue);
                    return;
                }
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AddLogEntry($"Could not open log file: {ex.Message}", ThemeColors.ErrorRed);
            }
        }

        private static void WriteToLogFile(string line, string path)
        {
            try
            {
                lock (_logFileLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));

                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 2 * 1024 * 1024)
                    {
                        string bak = path + ".bak";
                        if (File.Exists(bak)) File.Delete(bak);
                        File.Move(path, bak);
                    }

                    File.AppendAllText(path, line + Environment.NewLine, System.Text.Encoding.UTF8);
                }
            }
            catch { }
        }

        public void AddLogEntry(string message, Color color)
        {
            if (logOutput.IsDisposed) return;
            if (logOutput.InvokeRequired) { logOutput.BeginInvoke(new Action(() => AddLogEntry(message, color))); return; }

            string formatted = $"[{DateTime.Now:HH:mm:ss}] {message}";
            logOutput.SelectionStart  = logOutput.TextLength;
            logOutput.SelectionLength = 0;
            logOutput.SelectionColor  = color;
            logOutput.AppendText(formatted + Environment.NewLine);
            logOutput.SelectionStart = logOutput.TextLength;
            logOutput.ScrollToCaret();
            TrimLogBuffer();
            WriteToLogFile(formatted, _currentLogFilePath);
        }

        public void UpdateProgress(int value)
        {
            if (updateProgressBar.IsDisposed) return;
            if (updateProgressBar.InvokeRequired) { updateProgressBar.Invoke(new Action(() => UpdateProgress(value))); return; }
            int v = Math.Max(0, Math.Min(value, 100));
            updateProgressBar.Value = v;
            overallProgress.Value   = v;
            overallProgress.Text    = $"{v}%";
        }
    }
}
