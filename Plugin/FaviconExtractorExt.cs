using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FaviconExtractor.Networking;
using KeePass.Plugins;
using KeePass.Util;
using KeePassLib;

namespace FaviconExtractor
{
    public sealed class FaviconExtractorExt : Plugin
    {
        internal const string AutoNameKey = "FaviconExtractor.AutoNameIcons";
        internal const string CloseCountdownKey = "FaviconExtractor.CloseCountdownSeconds";
        internal const string ExternalServicesKey = "FaviconExtractor.UseExternalServices";
        private const int DefaultCloseCountdown = 3;
        private const int MaxCloseCountdown = 60;
        private bool AutoNameIcons => host.CustomConfig.GetBool(AutoNameKey, true);
        private bool UseExternalServices => host.CustomConfig.GetBool(ExternalServicesKey, true);

        private int CloseCountdownSeconds
        {
            get
            {
                long seconds = host.CustomConfig.GetLong(CloseCountdownKey, DefaultCloseCountdown);
                return seconds >= 0 && seconds <= MaxCloseCountdown ? (int)seconds : DefaultCloseCountdown;
            }
        }

        private const string ChooserWidthKey = "FaviconExtractor.IconChooser.Width";
        private const string ChooserHeightKey = "FaviconExtractor.IconChooser.Height";
        private IPluginHost host;
        private readonly FaviconWorkflowServices workflows;

        public FaviconExtractorExt() : this(new FaviconWorkflowServices()) { }

        internal FaviconExtractorExt(FaviconWorkflowServices workflows)
        {
            this.workflows = workflows ?? throw new ArgumentNullException(nameof(workflows));
        }
        private bool isExtractRunning;
        private CancellationTokenSource extractCancellationTokenSource;
        private Icon dialogIcon;
        private readonly object extractRunSync = new object();
        private ExtractionStatusForm activeExtractionStatusForm;
        private IconChooserForm activeIconChooser;
        private volatile bool isShuttingDown;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public override bool Initialize(IPluginHost pluginHost)
        {
            if (pluginHost == null)
            {
                return false;
            }

            isShuttingDown = false;
            host = pluginHost;
            return true;
        }

        public override string UpdateUrl
        {
            get { return "https://raw.githubusercontent.com/zeynelozturk/KeepassFaviconExtractor/master/update.txt"; }
        }

        public override ToolStripMenuItem GetMenuItem(PluginMenuType type)
        {
            if (type == PluginMenuType.Main)
            {
                ToolStripMenuItem root = new ToolStripMenuItem("Favicon Extractor");
                root.DropDown.ShowItemToolTips = true;
                // set small icon from Assets (if available)
                Image icon = LoadMenuIcon();
                if (icon != null)
                {
                    root.Image = icon;
                }

                root.DropDownItems.Add(CreateMenuItem("Extract website favicon", OnExtractFaviconClick, icon));
                ToolStripMenuItem chooseItem = CreateMenuItem("Choose another icon…", OnChooseAnotherIconClick);
                root.DropDownItems.Add(chooseItem);
                root.DropDownOpening += (_, __) =>
                {
                    PwEntry[] entries = host != null ? host.MainWindow.GetSelectedEntries() : null;
                    string reason;
                    chooseItem.Enabled = !isExtractRunning && !isShuttingDown && entries != null && entries.Length == 1
                        && CanChooseIcon(entries[0].Strings.ReadSafe(PwDefs.UrlField), out reason);
                    chooseItem.ToolTipText = "Select one entry with an HTTP/HTTPS website or image URL. Android-only entries use automatic extraction.";
                };
                root.DropDownItems.Add(CreateMenuItem("Download missing database favicons...", OnDownloadMissingFaviconsClick));
                Image optionsIcon = host?.Resources?.GetObject("B16x16_Misc") as Image;
                root.DropDownItems.Add(CreateMenuItem("Options…", OnOptionsClick, optionsIcon));
                return root;
            }

            if (type == PluginMenuType.Entry)
            {
                return CreateMenuItem("Extract website favicon", OnExtractFaviconClick, LoadMenuIcon());
            }

            return null;
        }

        public override void Terminate()
        {
            isShuttingDown = true;
            RequestExtractionCancel();
            if (activeIconChooser != null) activeIconChooser.Abort();

            ExtractionStatusForm statusForm = null;
            lock (extractRunSync)
            {
                statusForm = activeExtractionStatusForm;
            }

            CloseStatusFormSafe(statusForm);
            host = null;
        }

        private void RequestExtractionCancel()
        {
            CancellationTokenSource cts = null;
            lock (extractRunSync)
            {
                cts = extractCancellationTokenSource;
            }

            if (cts != null && !cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        }

        private static void CloseStatusFormSafe(Form form)
        {
            if (form == null || form.IsDisposed)
            {
                return;
            }

            if (form.InvokeRequired)
            {
                form.BeginInvoke(new Action<Form>(CloseStatusFormSafe), form);
                return;
            }

            form.Close();
        }

        private void RegisterActiveStatusForm(ExtractionStatusForm statusForm)
        {
            lock (extractRunSync)
            {
                activeExtractionStatusForm = statusForm;
            }
        }

        private void UnregisterActiveStatusForm(ExtractionStatusForm statusForm)
        {
            lock (extractRunSync)
            {
                if (ReferenceEquals(activeExtractionStatusForm, statusForm))
                {
                    activeExtractionStatusForm = null;
                }
            }
        }

        private ToolStripMenuItem CreateMenuItem(string text, EventHandler onClick, Image icon = null)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text);
            if (icon != null)
            {
                item.Image = icon;
            }
            item.Click += onClick;
            return item;
        }

        private Image menuIcon;
        private Image LoadMenuIcon()
        {
            if (menuIcon != null)
                return menuIcon;

            // Prefer the embedded resource first (if it was packaged into the DLL).
            const string preferredFileName = "FaviconExtractorIcon_small.png";
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                string[] resources = asm.GetManifestResourceNames();
                string match = resources.FirstOrDefault(r => r.EndsWith(preferredFileName, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(match))
                {
                    using (Stream rs = asm.GetManifestResourceStream(match))
                    using (Image img = Image.FromStream(rs))
                    {
                        menuIcon = new Bitmap(img, new Size(16, 16));
                        return menuIcon;
                    }
                }
            }
            catch
            {
                // ignore and fall back to filesystem search
            }

            // If not embedded, search upward from several likely base directories and look for an Assets folder containing the preferred file.
            string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            string[] baseDirs = new[] { assemblyDir, AppDomain.CurrentDomain.BaseDirectory, Directory.GetCurrentDirectory() };

            foreach (string baseDir in baseDirs)
            {
                try
                {
                    DirectoryInfo dir = new DirectoryInfo(baseDir);
                    int levels = 0;
                    while (dir != null && levels < 6)
                    {
                        string candidate = Path.Combine(dir.FullName, "Assets", preferredFileName);
                        if (File.Exists(candidate))
                        {
                            try
                            {
                                using (FileStream fs = File.OpenRead(candidate))
                                using (Image img = Image.FromStream(fs))
                                {
                                    menuIcon = new Bitmap(img, new Size(16, 16));
                                    return menuIcon;
                                }
                            }
                            catch
                            {
                                // fallthrough to continue searching
                            }
                        }

                        dir = dir.Parent;
                        levels++;
                    }
                }
                catch
                {
                    // ignore and try next baseDir
                }
            }

            return null;
        }

        private static bool CanChooseIcon(string url, out string reason)
        {
            Uri uri;
            bool valid = Uri.TryCreate(url, UriKind.Absolute, out uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            reason = valid ? null : "Choose another icon requires an HTTP/HTTPS website or image URL. Android-only entries use automatic extraction.";
            return valid;
        }

        private async void OnChooseAnotherIconClick(object sender, EventArgs e)
        {
            if (host == null || isShuttingDown) return;
            var entries = host.MainWindow.GetSelectedEntries();
            if (entries == null || entries.Length != 1)
            {
                MessageBox.Show(host.MainWindow, "Select exactly one entry first.", "Favicon Extractor");
                return;
            }
            await RunIconChooserAsync(host.Database, entries[0], entries[0].Strings.ReadSafe(PwDefs.UrlField));
        }

        private async Task RunIconChooserAsync(PwDatabase database, PwEntry entry, string url)
        {
            if (host == null || isShuttingDown) return;
            var mainWindow = host.MainWindow;
            string reason;
            if (isExtractRunning)
            {
                MessageBox.Show(mainWindow, "A favicon operation is already running.", "Favicon Extractor");
                return;
            }
            if (!CanChooseIcon(url, out reason) || !TryValidateRunContext(database, out reason))
            {
                MessageBox.Show(mainWindow, reason, "Favicon Extractor");
                return;
            }

            isExtractRunning = true;
            using (var lifetime = new CancellationTokenSource())
            using (var searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                extractCancellationTokenSource = lifetime;
                IconChooserForm form = null;
                Task searchTask = Task.FromResult(0);
                object assignmentSync = new object();
                EventHandler<KeePass.Forms.FileClosingEventArgs> onClosing = (_, args) =>
                {
                    if (!ReferenceEquals(args.Database, database)) return;
                    lock (assignmentSync) lifetime.Cancel();
                    if (form != null && !form.IsDisposed) form.Abort();
                };
                mainWindow.FileClosingPre += onClosing;
                try
                {
                    var target = new IconChoiceTarget(database, entry);
                    target.Validate();
                    string currentContentKey = target.OriginalPng != null
                        ? PreparedIcon.GetContentKey(IconNormalizer.NormalizeToPng(target.OriginalPng, "image/png", "", lifetime.Token))
                        : null;
                    Image currentImage = null;
                    if (target.OriginalPng != null)
                    {
                        using (var stream = new MemoryStream(target.OriginalPng))
                        using (var image = Image.FromStream(stream)) currentImage = new Bitmap(image);
                    }
                    else if ((int)entry.IconId < mainWindow.ClientIcons.Images.Count)
                        currentImage = new Bitmap(mainWindow.ClientIcons.Images[(int)entry.IconId]);

                    var config = host.CustomConfig;
                    long width = config.GetLong(ChooserWidthKey, 0);
                    long height = config.GetLong(ChooserHeightKey, 0);
                    Size savedSize = width > 0 && width <= int.MaxValue && height > 0 && height <= int.MaxValue
                        ? new Size((int)width, (int)height) : Size.Empty;
                    form = new IconChooserForm(entry.Strings.ReadSafe(PwDefs.TitleField), currentImage, currentContentKey, savedSize);
                    form.Icon = GetDialogIcon();
                    activeIconChooser = form;
                    form.FormClosed += (_, __) =>
                    {
                        Size? resized = form.ResizedWindowSize;
                        if (resized.HasValue)
                        {
                            config.SetLong(ChooserWidthKey, resized.Value.Width);
                            config.SetLong(ChooserHeightKey, resized.Value.Height);
                        }
                        lifetime.Cancel();
                    };
                    form.Show(mainWindow);
                    Uri directImageUri;
                    bool directImage = TryGetDirectImageUrl(url, out directImageUri);
                    searchTask = RunChooserSearchAsync(form, url, directImage, searchCancellation.Token);
                    PreparedIcon selected = await form.Completion;
                    searchCancellation.Cancel();
                    await searchTask;
                    if (selected == null || lifetime.IsCancellationRequested) return;
                    if (!TryValidateRunContext(database, out reason)) throw new InvalidOperationException(reason);
                    target.Validate();
                    string iconName = AutoNameIcons ? new Uri(url).Host : null;
                    // Preserve the existing off-UI-thread assignment workaround.
                    await Task.Run(() =>
                    {
                        lock (assignmentSync)
                        {
                            lifetime.Token.ThrowIfCancellationRequested();
                            target.Validate();
                            KeePassIconAssigner.AssignNormalizedPngToEntry(database, entry, selected.PngBytes, iconName);
                        }
                    }, lifetime.Token);
                    if (!isShuttingDown && database.IsOpen) RefreshEntryListIcons(entry);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!isShuttingDown && !lifetime.IsCancellationRequested)
                        MessageBox.Show(mainWindow, ex.Message, "Choose another icon", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally
                {
                    searchCancellation.Cancel();
                    await searchTask;
                    mainWindow.FileClosingPre -= onClosing;
                    if (form != null)
                    {
                        if (!form.IsDisposed) form.Abort();
                        form.Dispose();
                    }
                    activeIconChooser = null;
                    extractCancellationTokenSource = null;
                    isExtractRunning = false;
                }
            }
        }

        private async Task RunChooserSearchAsync(IconChooserForm form, string url, bool directImage, CancellationToken token)
        {
            // Progress captures the KeePass UI context and guards against queued callbacks after close.
            var icons = new Progress<PreparedIcon>(icon => { if (!form.IsDisposed && !token.IsCancellationRequested) form.AddResult(icon); });
            var status = new Progress<string>(line => { if (!form.IsDisposed && !token.IsCancellationRequested) form.SetStatus(line); });
            try
            {
                bool useExternalServices = UseExternalServices;
                var result = await Task.Run(() => workflows.SearchAlternatives(url, directImage,
                    icon => ((IProgress<PreparedIcon>)icons).Report(icon),
                    line => ((IProgress<string>)status).Report(line), token, useExternalServices), token);
                if (!form.IsDisposed && !token.IsCancellationRequested) form.CompleteSearch(result);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!form.IsDisposed) form.SetStatus("Search failed: " + ex.Message + " Available icons can still be used."); }
            finally { if (!form.IsDisposed) form.StopSearchProgress(); }
        }

        private async void OnExtractFaviconClick(object sender, EventArgs e)
        {
            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            if (isShuttingDown)
            {
                return;
            }

            ExtractionStatusForm statusForm = new ExtractionStatusForm();
            PwEntry[] chooserEntries = host.MainWindow.GetSelectedEntries();
            statusForm.SetIconSearchVisible(chooserEntries != null
                ? chooserEntries.Length == 1 : host.MainWindow.GetSelectedEntry(false) != null);
            Icon windowIcon = GetDialogIcon();
            if (windowIcon != null)
            {
                statusForm.Icon = windowIcon;
                statusForm.ShowIcon = true;
            }
            statusForm.PositionNearOwner(host.MainWindow as Form);
            statusForm.AttachCancelAction(() =>
            {
                RequestExtractionCancel();
            });
            statusForm.AttachRetryAction(() =>
            {
                if (isExtractRunning)
                {
                    return;
                }

                _ = RunExtractFaviconWorkflowAsync(statusForm);
            });
            RegisterActiveStatusForm(statusForm);
            statusForm.Show(host.MainWindow);

            await RunExtractFaviconWorkflowAsync(statusForm).ConfigureAwait(true);
        }

        private async System.Threading.Tasks.Task RunExtractFaviconWorkflowAsync(ExtractionStatusForm statusForm)
        {
            if (statusForm == null || statusForm.IsDisposed)
            {
                return;
            }

            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            isExtractRunning = true;
            extractCancellationTokenSource = new CancellationTokenSource();
            statusForm.BeginProgress();

            try
            {
                PwEntry[] selectedEntries = host.MainWindow.GetSelectedEntries();
                if (selectedEntries == null || selectedEntries.Length == 0)
                {
                    PwEntry selectedEntry = host.MainWindow.GetSelectedEntry(false);
                    if (selectedEntry != null)
                    {
                        selectedEntries = new[] { selectedEntry };
                    }
                }

                if (selectedEntries == null || selectedEntries.Length == 0)
                {
                    statusForm.AppendLineSafe(string.Empty);
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: Select at least one entry first.");
                    statusForm.MarkFailed();
                    return;
                }

                statusForm.SetIconSearchVisible(selectedEntries.Length == 1);
                CancellationToken cancellationToken = extractCancellationTokenSource.Token;
                PwDatabase runDatabase = host.Database;
                if (!TryValidateRunContext(runDatabase, out string contextReason))
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: " + contextReason);
                    statusForm.MarkFailed();
                    return;
                }

                if (selectedEntries.Length == 1)
                {
                    PwEntry selectedEntry = selectedEntries[0];
                    string url = selectedEntry.Strings.ReadSafe(PwDefs.UrlField);
                    if (string.IsNullOrWhiteSpace(url)
                        && !TryGetAndroidPackage(selectedEntry, url, out string androidPackage))
                    {
                        using (PromptDialog dialog = new PromptDialog())
                        {
                            dialog.Icon = GetDialogIcon();
                            DialogResult promptResult = dialog.ShowDialog(host.MainWindow);
                            if (promptResult != DialogResult.OK)
                            {
                                statusForm.AppendLineSafe("Cancelled by user.");
                                statusForm.MarkCanceled();
                                return;
                            }
                            url = dialog.PromptedUrl;
                        }

                        if (string.IsNullOrWhiteSpace(url))
                        {
                            statusForm.AppendLineSafe(string.Empty);
                            statusForm.AppendLineSafe("Extraction failed.");
                            statusForm.AppendLineSafe("Reason: No URL was provided.");
                            statusForm.MarkFailed();
                            return;
                        }
                    }

                    AssignmentAttemptResult assignmentResult = await ProcessEntryExtractionAsync(
                        selectedEntry,
                        url,
                        cancellationToken,
                        statusForm.AppendLineSafe,
                        runDatabase,
                        false,
                        false).ConfigureAwait(true);

                    cancellationToken.ThrowIfCancellationRequested();

                    if (assignmentResult.Success)
                    {
                        statusForm.SetAssignedIconPreview(assignmentResult.AssignedIconPngBytes);
                        if (!string.IsNullOrWhiteSpace(assignmentResult.WarningMessage))
                        {
                            statusForm.AppendLineSafe("Warning: " + assignmentResult.WarningMessage);
                        }
                        statusForm.AppendLineSafe(string.Empty);
                        statusForm.AppendLineSafe("Success: icon assigned.");
                        string chooserReason;
                        if (CanChooseIcon(url, out chooserReason))
                            statusForm.AttachChooseAction(() =>
                            {
                                statusForm.Close();
                                _ = RunIconChooserAsync(runDatabase, selectedEntry, url);
                            });
                        int seconds = CloseCountdownSeconds;
                        if (seconds == 0)
                            statusForm.MarkCompleted();
                        else
                            statusForm.MarkCompletedWithCountdown(seconds);
                        return;
                    }

                    statusForm.AppendLineSafe(string.Empty);
                    statusForm.AppendLineSafe("Extraction failed.");
                    if (!string.IsNullOrWhiteSpace(assignmentResult.FailureReason))
                    {
                        statusForm.AppendLineSafe("Reason: " + assignmentResult.FailureReason);
                    }

                    statusForm.MarkFailed();
                    return;
                }

                int totalAssigned = 0;
                int totalFailed = 0;
                int totalSkipped = 0;
                List<string> failedEntries = new List<string>();

                statusForm.AppendLineSafe(string.Format("Processing {0} selected entries...", selectedEntries.Length));
                statusForm.AppendLineSafe(string.Empty);

                for (int i = 0; i < selectedEntries.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!TryValidateRunContext(runDatabase, out string runningContextReason))
                    {
                        statusForm.AppendLineSafe(string.Empty);
                        statusForm.AppendLineSafe("Selection run stopped.");
                        statusForm.AppendLineSafe("Reason: " + runningContextReason);
                        statusForm.MarkFailed();
                        return;
                    }

                    PwEntry currentEntry = selectedEntries[i];
                    if (currentEntry == null)
                    {
                        totalSkipped++;
                        continue;
                    }

                    string entryTitle = currentEntry.Strings.ReadSafe(PwDefs.TitleField);
                    if (string.IsNullOrWhiteSpace(entryTitle))
                    {
                        entryTitle = "(untitled)";
                    }

                    string entryUrl = currentEntry.Strings.ReadSafe(PwDefs.UrlField);
                    if (string.IsNullOrWhiteSpace(entryUrl)
                        && !TryGetAndroidPackage(currentEntry, entryUrl, out string androidPackage))
                    {
                        totalSkipped++;
                        statusForm.AppendLineSafe(string.Format("[{0}/{1}] '{2}': Skipped (no URL configured).", i + 1, selectedEntries.Length, entryTitle));
                        statusForm.AppendLineSafe(string.Empty);
                        continue;
                    }

                    string displaySource = entryUrl;
                    if (string.IsNullOrWhiteSpace(displaySource)
                        && TryGetAndroidPackage(currentEntry, entryUrl, out string fallbackAndroidPackage))
                    {
                        displaySource = "androidapp://" + fallbackAndroidPackage;
                    }

                    statusForm.AppendLineSafe(string.Format("[{0}/{1}] Extracting favicon for '{2}' ({3})...", i + 1, selectedEntries.Length, entryTitle, displaySource));

                    AssignmentAttemptResult assignmentResult = await ProcessEntryExtractionAsync(
                        currentEntry,
                        entryUrl,
                        cancellationToken,
                        message => statusForm.AppendLineSafe("  -> " + message),
                        runDatabase,
                        true,
                        false).ConfigureAwait(true);

                    if (assignmentResult.Success)
                    {
                        totalAssigned++;
                        statusForm.SetAssignedIconPreview(assignmentResult.AssignedIconPngBytes);
                        statusForm.AppendLineSafe(string.Format("  -> Success: Icon assigned to '{0}'.", entryTitle));
                    }
                    else
                    {
                        totalFailed++;
                        failedEntries.Add(entryTitle);
                        statusForm.AppendLineSafe(string.Format("  -> Error: {0}", assignmentResult.FailureReason));
                    }

                    statusForm.AppendLineSafe(string.Empty);
                }

                RefreshEntryListIcons(null);

                statusForm.AppendLineSafe("========================================");
                statusForm.AppendLineSafe(string.Format("Selection run finished: {0} assigned, {1} failed, {2} skipped.", totalAssigned, totalFailed, totalSkipped));
                if (failedEntries.Count > 0)
                {
                    statusForm.AppendLineSafe("Failed entries: " + BuildCroppedFailedEntriesText(failedEntries));
                }
                statusForm.AppendLineSafe("========================================");

                if (totalAssigned > 0)
                {
                    statusForm.MarkCompleted();
                }
                else
                {
                    statusForm.MarkFailed();
                }
                return;
            }
            catch (OperationCanceledException)
            {
                statusForm.AppendLineSafe("Canceled. Existing icon was left unchanged.");
                statusForm.MarkCanceled();
            }
            catch (Exception ex)
            {
                statusForm.AppendLineSafe(string.Empty);
                statusForm.AppendLineSafe("Extraction failed.");
                statusForm.AppendLineSafe("Reason: " + ex.Message);
                statusForm.MarkFailed();
            }
            finally
            {
                if (extractCancellationTokenSource != null)
                {
                    extractCancellationTokenSource.Dispose();
                    extractCancellationTokenSource = null;
                }

                isExtractRunning = false;
                UnregisterActiveStatusForm(statusForm);
            }
        }

        private async void OnDownloadMissingFaviconsClick(object sender, EventArgs e)
        {
            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            if (isShuttingDown)
            {
                return;
            }

            ExtractionStatusForm statusForm = new ExtractionStatusForm();
            Icon windowIcon = GetDialogIcon();
            if (windowIcon != null)
            {
                statusForm.Icon = windowIcon;
                statusForm.ShowIcon = true;
            }

            statusForm.PositionNearOwner(host.MainWindow as Form);
            statusForm.AttachCancelAction(() =>
            {
                RequestExtractionCancel();
            });
            statusForm.AttachRetryAction(() =>
            {
                if (isExtractRunning || isShuttingDown)
                {
                    return;
                }

                _ = RunBulkDownloadMissingFaviconsWorkflowAsync(statusForm);
            });
            RegisterActiveStatusForm(statusForm);
            statusForm.Show(host.MainWindow);

            await RunBulkDownloadMissingFaviconsWorkflowAsync(statusForm).ConfigureAwait(true);
        }

        private async System.Threading.Tasks.Task RunBulkDownloadMissingFaviconsWorkflowAsync(ExtractionStatusForm statusForm)
        {
            if (statusForm == null || statusForm.IsDisposed)
            {
                return;
            }

            if (host == null || host.MainWindow == null)
            {
                return;
            }

            if (isExtractRunning)
            {
                return;
            }

            isExtractRunning = true;
            extractCancellationTokenSource = new CancellationTokenSource();
            statusForm.BeginProgress();

            int totalAssigned = 0;
            int totalFailed = 0;
            List<string> failedEntries = new List<string>();

            try
            {
                if (host.Database == null || !host.Database.IsOpen)
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: No database is currently open in KeePass.");
                    statusForm.MarkFailed();
                    return;
                }

                PwDatabase runDatabase = host.Database;
                CancellationToken cancellationToken = extractCancellationTokenSource.Token;

                if (!TryValidateRunContext(runDatabase, out string contextReason))
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: " + contextReason);
                    statusForm.MarkFailed();
                    return;
                }

                var allEntries = runDatabase.RootGroup.GetEntries(true);
                List<PwEntry> keyIconEntriesToProcess = new List<PwEntry>();
                List<PwEntry> anyBuiltInEntriesToProcess = new List<PwEntry>();
                int skippedWithCustomIcon = 0;
                int skippedNoOrInvalidUrl = 0;
                int skippedSearchDisabled = 0;

                foreach (PwEntry entry in allEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (entry == null)
                    {
                        continue;
                    }

                    // Respect KeePass's effective/inherited search-enabled state for entries.
                    // If KeePass would exclude this entry from searches, skip it in the bulk operation.
                    if (!entry.GetSearchingEnabled())
                    {
                        skippedSearchDisabled++;
                        continue;
                    }

                    bool hasCustomIcon = entry.CustomIconUuid != null && !entry.CustomIconUuid.IsZero;
                    if (hasCustomIcon)
                    {
                        skippedWithCustomIcon++;
                        continue;
                    }

                    string entryUrl = entry.Strings.ReadSafe(PwDefs.UrlField);
                    if (!TryGetPublicHttpsUri(entryUrl, out _))
                    {
                        skippedNoOrInvalidUrl++;
                        continue;
                    }

                    anyBuiltInEntriesToProcess.Add(entry);
                    if (entry.IconId == PwIcon.Key)
                    {
                        keyIconEntriesToProcess.Add(entry);
                    }
                }

                if (anyBuiltInEntriesToProcess.Count == 0)
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: No entries without custom icons and with public HTTPS URLs were found.");
                    statusForm.AppendLineSafe(string.Format("Skipped entries: {0} with existing custom icon, {1} excluded from search, {2} without valid HTTPS URL.", skippedWithCustomIcon, skippedSearchDisabled, skippedNoOrInvalidUrl));
                    statusForm.MarkFailed();
                    return;
                }

                bool replaceAnyKeePassBasedIcons;
                using (BulkDownloadConfirmationDialog confirmationDialog = new BulkDownloadConfirmationDialog(keyIconEntriesToProcess, anyBuiltInEntriesToProcess))
                {
                    Icon dialogWindowIcon = GetDialogIcon();
                    if (dialogWindowIcon != null)
                    {
                        confirmationDialog.Icon = dialogWindowIcon;
                        confirmationDialog.ShowIcon = true;
                    }

                    confirmationDialog.PositionNearOwner(host.MainWindow as Form);
                    DialogResult confirmationResult = confirmationDialog.ShowDialog(host.MainWindow);
                    if (confirmationResult != DialogResult.OK)
                    {
                        statusForm.MarkCompletedWithCountdown(0);
                        statusForm.Close();
                        return;
                    }

                    replaceAnyKeePassBasedIcons = confirmationDialog.ReplaceAnyKeePassBasedIcons;
                }

                List<PwEntry> entriesToProcess = replaceAnyKeePassBasedIcons
                    ? anyBuiltInEntriesToProcess
                    : keyIconEntriesToProcess;

                int skippedWithNonDefaultIcon = replaceAnyKeePassBasedIcons
                    ? 0
                    : (anyBuiltInEntriesToProcess.Count - keyIconEntriesToProcess.Count);

                if (entriesToProcess.Count == 0)
                {
                    statusForm.AppendLineSafe("Extraction failed.");
                    statusForm.AppendLineSafe("Reason: No entries matched the selected mode.");
                    statusForm.MarkFailed();
                    return;
                }

                statusForm.AppendLineSafe("Mode: " + (replaceAnyKeePassBasedIcons ? "Replace any KeePass based icons" : "Replace default 'Key' icons only"));
                statusForm.AppendLineSafe(string.Format("Found {0} eligible entries.", entriesToProcess.Count));
                statusForm.AppendLineSafe(string.Format("Skipped entries: {0} with existing custom icon, {1} excluded from search, {2} with non-default built-in icon, {3} without valid HTTPS URL.", skippedWithCustomIcon, skippedSearchDisabled, skippedWithNonDefaultIcon, skippedNoOrInvalidUrl));
                statusForm.AppendLineSafe("Safety: private/loopback or unresolved targets are blocked during icon fetch.");
                statusForm.AppendLineSafe(string.Empty);

                for (int i = 0; i < entriesToProcess.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!TryValidateRunContext(runDatabase, out string runningContextReason))
                    {
                        statusForm.AppendLineSafe(string.Empty);
                        statusForm.AppendLineSafe("Bulk download stopped.");
                        statusForm.AppendLineSafe("Reason: " + runningContextReason);
                        statusForm.MarkFailed();
                        return;
                    }

                    PwEntry currentEntry = entriesToProcess[i];
                    string entryTitle = currentEntry.Strings.ReadSafe(PwDefs.TitleField);
                    string entryUrl = currentEntry.Strings.ReadSafe(PwDefs.UrlField);

                    statusForm.AppendLineSafe(string.Format("[{0}/{1}] Extracting favicon for '{2}' ({3})...", i + 1, entriesToProcess.Count, entryTitle, entryUrl));

                    AssignmentAttemptResult assignmentResult = await ProcessEntryExtractionAsync(
                        currentEntry,
                        entryUrl,
                        cancellationToken,
                        message => statusForm.AppendLineSafe("  -> " + message),
                        runDatabase,
                        true,
                        true).ConfigureAwait(true);

                    if (assignmentResult.Success)
                    {
                        totalAssigned++;
                        statusForm.SetAssignedIconPreview(assignmentResult.AssignedIconPngBytes);
                        statusForm.AppendLineSafe(string.Format("  -> Success: Icon assigned to '{0}'.", entryTitle));
                    }
                    else
                    {
                        totalFailed++;
                        string failedEntryName = string.IsNullOrWhiteSpace(entryTitle) ? "(untitled)" : entryTitle;
                        failedEntries.Add(failedEntryName);
                        statusForm.AppendLineSafe(string.Format("  -> Error: {0}", assignmentResult.FailureReason));
                    }

                    statusForm.AppendLineSafe(string.Empty);
                }

                RefreshEntryListIcons(null);

                statusForm.AppendLineSafe("========================================");
                statusForm.AppendLineSafe(string.Format("Bulk download finished: {0} assigned, {1} failed.", totalAssigned, totalFailed));
                if (failedEntries.Count > 0)
                {
                    statusForm.AppendLineSafe("Failed entries: " + BuildCroppedFailedEntriesText(failedEntries));
                }
                statusForm.AppendLineSafe("========================================");

                if (totalAssigned > 0)
                {
                    statusForm.MarkCompleted();
                }
                else
                {
                    statusForm.MarkFailed();
                }
            }
            catch (OperationCanceledException)
            {
                RefreshEntryListIcons(null);
                statusForm.AppendLineSafe(string.Empty);
                statusForm.AppendLineSafe("Bulk download canceled by user.");
                statusForm.AppendLineSafe(string.Format("Progress: {0} favicons assigned.", totalAssigned));
                statusForm.MarkCanceled();
            }
            catch (Exception ex)
            {
                RefreshEntryListIcons(null);
                statusForm.AppendLineSafe(string.Empty);
                statusForm.AppendLineSafe("Extraction failed.");
                statusForm.AppendLineSafe("Reason: " + ex.Message);
                statusForm.MarkFailed();
            }
            finally
            {
                if (extractCancellationTokenSource != null)
                {
                    extractCancellationTokenSource.Dispose();
                    extractCancellationTokenSource = null;
                }

                isExtractRunning = false;
                UnregisterActiveStatusForm(statusForm);
            }
        }

        private static bool TryGetAndroidPackage(PwEntry entry, string entryUrl, out string packageName)
        {
            return AndroidAppIdentifier.TryGetPackage(
                entryUrl,
                entry == null ? null : entry.Strings.ReadSafe("AndroidApp1"),
                entry == null ? null : entry.Strings.ReadSafe("AndroidApp"),
                out packageName);
        }

        private async System.Threading.Tasks.Task<AssignmentAttemptResult> ProcessEntryExtractionAsync(
            PwEntry targetEntry,
            string entryUrl,
            CancellationToken cancellationToken,
            Action<string> onStatus,
            PwDatabase expectedDatabase = null,
            bool suppressEntrySelectionRefresh = false,
            bool enforceStrictNetworkSafety = false)
        {
            if (targetEntry == null)
            {
                return AssignmentAttemptResult.Fail("The target entry is null.");
            }

            if (string.IsNullOrWhiteSpace(entryUrl))
            {
                if (!TryGetAndroidPackage(targetEntry, entryUrl, out string fallbackPackage))
                {
                    return AssignmentAttemptResult.Fail("No URL was provided.");
                }

                entryUrl = "androidapp://" + fallbackPackage;
            }

            if (TryGetAndroidPackage(targetEntry, entryUrl, out string androidPackage))
            {
                return await ProcessAndroidAppIconExtractionAsync(
                    targetEntry,
                    androidPackage,
                    cancellationToken,
                    onStatus,
                    expectedDatabase,
                    suppressEntrySelectionRefresh).ConfigureAwait(true);
            }

            HtmlFaviconDiscoveryResult result;

            if (TryGetDirectImageUrl(entryUrl, out Uri directImageUri))
            {
                onStatus?.Invoke("Direct image URL detected. Attempting to fetch...");

                FaviconCandidate directCandidate = new FaviconCandidate
                {
                    IconUri = directImageUri,
                    Source = "Direct URL",
                    RelAttribute = "icon",
                    Score = 100
                };

                result = new HtmlFaviconDiscoveryResult
                {
                    PageUri = new Uri(entryUrl),
                    Candidates = new List<FaviconCandidate> { directCandidate },
                    BestCandidate = directCandidate,
                    UsedFallback = false
                };
            }
            else
            {
                onStatus?.Invoke("Searching icon candidates...");
                result = await workflows.Discover(entryUrl, cancellationToken, onStatus, UseExternalServices)
                    .ConfigureAwait(true);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (result == null || result.Candidates == null || result.Candidates.Count == 0)
            {
                string failureReason = "No usable icon candidates were found.";
                if (result != null && !string.IsNullOrWhiteSpace(result.DiscoveryNote))
                {
                    failureReason = result.DiscoveryNote;
                }

                return AssignmentAttemptResult.Fail(failureReason);
            }

            onStatus?.Invoke("Downloading and assigning icon...");
            string iconName = AutoNameIcons && Uri.TryCreate(entryUrl, UriKind.Absolute, out Uri lookupUri)
                ? lookupUri.Host
                : null;

            using (CancellationTokenSource assignmentTimeoutCts = new CancellationTokenSource(FaviconDiscoveryPreferences.AssignmentTimeout))
            using (CancellationTokenSource assignmentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, assignmentTimeoutCts.Token))
            {
                try
                {
                    return await TryAssignCandidatesToEntryAsync(
                        targetEntry,
                        result.Candidates,
                        result.PageUri,
                        iconName,
                        cancellationToken,
                        assignmentCts.Token,
                        new StringBuilder(),
                        onStatus,
                        expectedDatabase,
                        suppressEntrySelectionRefresh,
                        enforceStrictNetworkSafety).ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return AssignmentAttemptResult.Fail("Timed out while downloading/assigning icon.");
                }
            }
        }

        private static string BuildCroppedFailedEntriesText(IReadOnlyList<string> failedEntries)
        {
            if (failedEntries == null || failedEntries.Count == 0)
            {
                return string.Empty;
            }

            const int maxLength = 250;
            string failedEntriesText = string.Join(", ", failedEntries);
            if (failedEntriesText.Length <= maxLength)
            {
                return failedEntriesText;
            }

            return failedEntriesText.Substring(0, maxLength - 3) + "...";
        }

        private bool TryValidateRunContext(PwDatabase expectedDatabase, out string reason)
        {
            reason = null;

            if (isShuttingDown)
            {
                reason = "Plugin is shutting down.";
                return false;
            }

            if (host == null)
            {
                reason = "Plugin host is not available.";
                return false;
            }

            PwDatabase activeDatabase = host.Database;
            if (expectedDatabase == null || activeDatabase == null || !activeDatabase.IsOpen)
            {
                reason = "KeePass database is no longer open.";
                return false;
            }

            if (!ReferenceEquals(activeDatabase, expectedDatabase))
            {
                reason = "Active KeePass database changed during bulk operation.";
                return false;
            }

            return true;
        }

        private static bool TryGetPublicHttpsUri(string urlText, out Uri parsedUri)
        {
            parsedUri = null;

            if (string.IsNullOrWhiteSpace(urlText))
            {
                return false;
            }

            if (!Uri.TryCreate(urlText.Trim(), UriKind.Absolute, out Uri candidateUri))
            {
                return false;
            }

            if (!string.Equals(candidateUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            parsedUri = candidateUri;
            return true;
        }

        private void OnOptionsClick(object sender, EventArgs e)
        {
            if (host == null || isShuttingDown) return;

            using (var form = CreateOptionsForm())
            {
                form.Icon = GetDialogIcon();
                form.ShowDialog(host.MainWindow);
            }
        }

        internal OptionsForm CreateOptionsForm()
        {
            var config = host.CustomConfig;
            return new OptionsForm(AutoNameIcons, enabled => config.SetBool(AutoNameKey, enabled),
                CloseCountdownSeconds, seconds => config.SetLong(CloseCountdownKey, seconds),
                UseExternalServices, useExternal => config.SetBool(ExternalServicesKey, useExternal));
        }

        private Icon GetDialogIcon()
        {
            if (dialogIcon != null)
            {
                return dialogIcon;
            }

            try
            {
                Image image = LoadMenuIcon();
                if (image == null)
                {
                    return null;
                }

                using (Bitmap bitmap = new Bitmap(image))
                {
                    IntPtr hIcon = bitmap.GetHicon();
                    try
                    {
                        using (Icon sourceIcon = Icon.FromHandle(hIcon))
                        {
                            dialogIcon = (Icon)sourceIcon.Clone();
                        }
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                dialogIcon = null;
            }

            return dialogIcon;
        }

        private async System.Threading.Tasks.Task<AssignmentAttemptResult> TryAssignCandidatesToEntryAsync(
            PwEntry selectedEntry,
            IReadOnlyList<FaviconCandidate> candidates,
            Uri pageUri,
            string iconName,
            CancellationToken userCancellationToken,
            CancellationToken cancellationToken,
            StringBuilder sb,
            Action<string> onStatus,
            PwDatabase expectedDatabase = null,
            bool suppressEntrySelectionRefresh = false,
            bool enforceStrictNetworkSafety = false)
        {
            PwDatabase database = expectedDatabase ?? (host != null ? host.Database : null);
            if (database == null || !database.IsOpen)
            {
                return AssignmentAttemptResult.Fail("No open KeePass database.");
            }

            ReportStatus(onStatus, "Candidates found: " + candidates.Count);

            int maxAttempts = Math.Max(1, FaviconDiscoveryPreferences.MaxAssignmentAttempts);
            int attemptedCount = 0;
            bool hitAttemptLimit = false;

            if (candidates == null || candidates.Count == 0)
            {
                return AssignmentAttemptResult.Fail("No ranked icon candidates to assign.");
            }

            HashSet<string> attemptedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool attemptedHtmlCandidate = false;
            Exception lastError = null;
            bool assigned = false;
            FaviconCandidate assignedCandidate = null;
            PwUuid assignedUuid = null;
            int assignedNormalizedPngSize = 0;
            byte[] assignedNormalizedPngBytes = null;
            int assignedCandidateIndex = -1;
            int highestFailedScoreBeforeAssignment = int.MinValue;

            for (int i = 0; i < candidates.Count; i++)
            {
                FaviconCandidate candidate = candidates[i];
                if (candidate == null || candidate.IconUri == null)
                {
                    continue;
                }

                string candidateUrl = candidate.IconUri.AbsoluteUri;
                if (!attemptedUrls.Add(candidateUrl))
                {
                    continue;
                }

                if (IsHtmlCandidate(candidate))
                {
                    attemptedHtmlCandidate = true;
                }

                if (IsUnsupportedForAssignment(candidate))
                {
                    sb.AppendLine("Candidate #" + (i + 1) + " skipped: unsupported image format for .NET Framework decoder.");
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " skipped (unsupported format).");
                    continue;
                }

                if (attemptedCount >= maxAttempts)
                {
                    hitAttemptLimit = true;
                    break;
                }

                try
                {
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " info: source="
                        + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source)
                        + ", type=" + (string.IsNullOrWhiteSpace(candidate.TypeAttribute) ? "(none)" : candidate.TypeAttribute)
                        + ", url=" + candidate.IconUri.AbsoluteUri);
                    ReportStatus(onStatus, "Trying candidate #" + (i + 1) + "...");
                    attemptedCount++;
                    cancellationToken.ThrowIfCancellationRequested();

                    if (enforceStrictNetworkSafety)
                    {
                        UriSafetyClassification safety = await NetworkSafety
                            .ClassifyUriSafetyAsync(candidate.IconUri, FaviconDiscoveryPreferences.FallbackProbeTimeout, cancellationToken)
                            .ConfigureAwait(true);
                        cancellationToken.ThrowIfCancellationRequested();

                        if (safety != UriSafetyClassification.Public)
                        {
                            throw new InvalidOperationException(safety == UriSafetyClassification.Unknown
                                ? "Candidate URL could not be validated as public."
                                : "Candidate URL resolves to private or loopback address.");
                        }
                    }

                    Stopwatch downloadStopwatch = Stopwatch.StartNew();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " downloading...");
                    byte[] sourceBytes = await workflows.Download(candidate.IconUri, cancellationToken, enforceStrictNetworkSafety)
                        .ConfigureAwait(true);
                    downloadStopwatch.Stop();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " download completed (" + downloadStopwatch.ElapsedMilliseconds + "ms).");

                    bool candidateIsSvg = IsLikelySvgCandidate(candidate, sourceBytes);
                    if (candidateIsSvg)
                    {
                        ReportStatus(onStatus, "Candidate #" + (i + 1) + " identified as SVG source.");
                    }

                    Stopwatch normalizeAssignStopwatch = Stopwatch.StartNew();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " normalizing/assigning...");
                    AssignmentExecutionResult assignedResult = await ExecuteNormalizeAndAssignAsync(
                        database,
                        selectedEntry,
                        sourceBytes,
                        candidate.TypeAttribute,
                        candidate.IconUri.AbsoluteUri,
                        iconName,
                        cancellationToken).ConfigureAwait(true);
                    normalizeAssignStopwatch.Stop();
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " normalize/assign completed (" + normalizeAssignStopwatch.ElapsedMilliseconds + "ms).");

                    if (!suppressEntrySelectionRefresh)
                    {
                        RefreshEntryListIcons(selectedEntry);
                    }

                    assigned = true;
                    assignedCandidate = candidate;
                    assignedCandidateIndex = i + 1;
                    assignedNormalizedPngSize = assignedResult.NormalizedPng.Length;
                    assignedNormalizedPngBytes = assignedResult.NormalizedPng;
                    assignedUuid = assignedResult.AssignedUuid;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    highestFailedScoreBeforeAssignment = Math.Max(highestFailedScoreBeforeAssignment, candidate.Score);
                    ReportStatus(onStatus, "Candidate #" + (i + 1) + " failed: " + ex.GetType().Name + " - " + ex.Message);
                }
            }

            if (assigned)
            {
                bool shouldPostAssignmentRescue = UseExternalServices && ShouldAttemptPostAssignmentRescue(
                    attemptedHtmlCandidate,
                    pageUri,
                    assignedCandidate,
                    highestFailedScoreBeforeAssignment);

                if (shouldPostAssignmentRescue)
                {
                    ReportStatus(onStatus, "Checking rescue candidates...");
                    List<FaviconCandidate> rescueCandidates = await TryDiscoverExternalRescueCandidatesAsync(pageUri, cancellationToken, sb, onStatus).ConfigureAwait(true);
                    List<FaviconCandidate> mergedRescueChain = BuildMergedRescueChain(candidates, rescueCandidates, attemptedUrls);

                    if (mergedRescueChain.Count > 0)
                    {
                        sb.AppendLine("Assigned candidate is tiny/unknown after higher-ranked failures; trying external rescue candidates.");

                        for (int i = 0; i < mergedRescueChain.Count; i++)
                        {
                            FaviconCandidate candidate = mergedRescueChain[i];
                            if (candidate == null || candidate.IconUri == null)
                            {
                                continue;
                            }

                            string candidateUrl = candidate.IconUri.AbsoluteUri;
                            if (!attemptedUrls.Add(candidateUrl))
                            {
                                continue;
                            }

                            if (IsUnsupportedForAssignment(candidate))
                            {
                                sb.AppendLine("Rescue candidate #" + (i + 1) + " skipped: unsupported image format for .NET Framework decoder.");
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " skipped (unsupported format).");
                                continue;
                            }

                            if (attemptedCount >= maxAttempts)
                            {
                                hitAttemptLimit = true;
                                break;
                            }

                            try
                            {
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " info: source="
                                    + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source)
                                    + ", type=" + (string.IsNullOrWhiteSpace(candidate.TypeAttribute) ? "(none)" : candidate.TypeAttribute)
                                    + ", url=" + candidate.IconUri.AbsoluteUri);
                                ReportStatus(onStatus, "Trying rescue candidate #" + (i + 1) + "...");
                                attemptedCount++;
                                cancellationToken.ThrowIfCancellationRequested();

                                if (enforceStrictNetworkSafety)
                                {
                                    UriSafetyClassification rescueSafety = await NetworkSafety
                                        .ClassifyUriSafetyAsync(candidate.IconUri, FaviconDiscoveryPreferences.FallbackProbeTimeout, cancellationToken)
                                        .ConfigureAwait(true);
                                    cancellationToken.ThrowIfCancellationRequested();

                                    if (rescueSafety != UriSafetyClassification.Public)
                                    {
                                        throw new InvalidOperationException(rescueSafety == UriSafetyClassification.Unknown
                                            ? "Rescue candidate URL could not be validated as public."
                                            : "Rescue candidate URL resolves to private or loopback address.");
                                    }
                                }

                                Stopwatch downloadStopwatch = Stopwatch.StartNew();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " downloading...");
                                byte[] sourceBytes = await workflows.Download(candidate.IconUri, cancellationToken, enforceStrictNetworkSafety)
                                    .ConfigureAwait(true);
                                downloadStopwatch.Stop();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " download completed (" + downloadStopwatch.ElapsedMilliseconds + "ms).");

                                bool rescueCandidateIsSvg = IsLikelySvgCandidate(candidate, sourceBytes);
                                if (rescueCandidateIsSvg)
                                {
                                    ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " identified as SVG source.");
                                }

                                Stopwatch normalizeAssignStopwatch = Stopwatch.StartNew();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalizing/assigning...");
                                AssignmentExecutionResult assignedResult = await ExecuteNormalizeAndAssignAsync(
                                    database,
                                    selectedEntry,
                                    sourceBytes,
                                    candidate.TypeAttribute,
                                    candidate.IconUri.AbsoluteUri,
                                    iconName,
                                    cancellationToken).ConfigureAwait(true);
                                normalizeAssignStopwatch.Stop();
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalize/assign completed (" + normalizeAssignStopwatch.ElapsedMilliseconds + "ms).");

                                if (!suppressEntrySelectionRefresh)
                                {
                                    RefreshEntryListIcons(selectedEntry);
                                }

                                sb.AppendLine("Assigned custom icon to entry.");
                                sb.AppendLine("Initially assigned from candidate #" + assignedCandidateIndex + ": " + assignedCandidate.IconUri);
                                sb.AppendLine("Replaced with rescue candidate #" + (i + 1) + ": " + candidate.IconUri);
                                sb.AppendLine("Assigned icon UUID: " + assignedResult.AssignedUuid);
                                sb.AppendLine("Normalized PNG size: " + assignedResult.NormalizedPng.Length + " bytes");
                                sb.AppendLine();
                                ReportStatus(onStatus, "Assigned from rescue candidate #" + (i + 1) + ".");
                                if (rescueCandidateIsSvg)
                                {
                                    ReportStatus(onStatus, "Assigned icon came from SVG conversion.");
                                }
                                return AssignmentAttemptResult.SuccessResult(assignedResult.NormalizedPng);
                            }
                            catch (OperationCanceledException)
                            {
                                if (!userCancellationToken.IsCancellationRequested && assignedNormalizedPngBytes != null)
                                {
                                    ReportStatus(onStatus, "Rescue canceled/timed out. Keeping assigned icon.");
                                    return AssignmentAttemptResult.SuccessResult(
                                        assignedNormalizedPngBytes,
                                        "Rescue attempt timed out or was canceled; kept initially assigned icon.");
                                }

                                throw;
                            }
                            catch (Exception ex)
                            {
                                lastError = ex;
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " failed: " + ex.GetType().Name + " - " + ex.Message);
                            }
                        }
                    }
                    else
                    {
                        sb.AppendLine("No additional external rescue candidates were available.");
                    }
                }

                sb.AppendLine("Assigned custom icon to entry.");
                sb.AppendLine("Assigned from candidate #" + assignedCandidateIndex + ": " + assignedCandidate.IconUri);
                sb.AppendLine("Assigned icon UUID: " + assignedUuid);
                sb.AppendLine("Normalized PNG size: " + assignedNormalizedPngSize + " bytes");
                sb.AppendLine();
                ReportStatus(onStatus, "Assigned from candidate #" + assignedCandidateIndex + ".");
                return AssignmentAttemptResult.SuccessResult(assignedNormalizedPngBytes);
            }

            if (UseExternalServices && ShouldAttemptExternalRescue(attemptedHtmlCandidate, pageUri))
            {
                ReportStatus(onStatus, "Checking rescue candidates...");
                List<FaviconCandidate> rescueCandidates = await TryDiscoverExternalRescueCandidatesAsync(pageUri, cancellationToken, sb, onStatus).ConfigureAwait(true);
                List<FaviconCandidate> mergedRescueChain = BuildMergedRescueChain(candidates, rescueCandidates, attemptedUrls);

                if (mergedRescueChain.Count > 0)
                {
                    sb.AppendLine("Primary HTML candidates failed during assignment; trying external rescue candidates.");

                    for (int i = 0; i < mergedRescueChain.Count; i++)
                    {
                        FaviconCandidate candidate = mergedRescueChain[i];
                        if (candidate == null || candidate.IconUri == null)
                        {
                            continue;
                        }

                        string candidateUrl = candidate.IconUri.AbsoluteUri;
                        if (!attemptedUrls.Add(candidateUrl))
                        {
                            continue;
                        }

                        if (IsUnsupportedForAssignment(candidate))
                        {
                            sb.AppendLine("Rescue candidate #" + (i + 1) + " skipped: unsupported image format for .NET Framework decoder.");
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " skipped (unsupported format).");
                            continue;
                        }

                        if (attemptedCount >= maxAttempts)
                        {
                            hitAttemptLimit = true;
                            break;
                        }

                        try
                        {
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " info: source="
                                + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source)
                                + ", type=" + (string.IsNullOrWhiteSpace(candidate.TypeAttribute) ? "(none)" : candidate.TypeAttribute)
                                + ", url=" + candidate.IconUri.AbsoluteUri);
                            ReportStatus(onStatus, "Trying rescue candidate #" + (i + 1) + "...");
                            attemptedCount++;
                            cancellationToken.ThrowIfCancellationRequested();

                            Stopwatch downloadStopwatch = Stopwatch.StartNew();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " downloading...");
                            byte[] sourceBytes = await workflows.Download(candidate.IconUri, cancellationToken, false)
                                .ConfigureAwait(true);
                            downloadStopwatch.Stop();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " download completed (" + downloadStopwatch.ElapsedMilliseconds + "ms).");

                            bool rescueCandidateIsSvg = IsLikelySvgCandidate(candidate, sourceBytes);
                            if (rescueCandidateIsSvg)
                            {
                                ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " identified as SVG source.");
                            }

                            Stopwatch normalizeAssignStopwatch = Stopwatch.StartNew();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalizing/assigning...");
                            AssignmentExecutionResult assignedResult = await ExecuteNormalizeAndAssignAsync(
                                database,
                                selectedEntry,
                                sourceBytes,
                                candidate.TypeAttribute,
                                candidate.IconUri.AbsoluteUri,
                                iconName,
                                cancellationToken).ConfigureAwait(true);
                            normalizeAssignStopwatch.Stop();
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " normalize/assign completed (" + normalizeAssignStopwatch.ElapsedMilliseconds + "ms).");

                            RefreshEntryListIcons(selectedEntry);

                            sb.AppendLine("Assigned custom icon to entry.");
                            sb.AppendLine("Assigned from rescue candidate #" + (i + 1) + ": " + candidate.IconUri);
                            sb.AppendLine("Assigned icon UUID: " + assignedResult.AssignedUuid);
                            sb.AppendLine("Normalized PNG size: " + assignedResult.NormalizedPng.Length + " bytes");
                            sb.AppendLine();
                            ReportStatus(onStatus, "Assigned from rescue candidate #" + (i + 1) + ".");
                            if (rescueCandidateIsSvg)
                            {
                                ReportStatus(onStatus, "Assigned icon came from SVG conversion.");
                            }
                            return AssignmentAttemptResult.SuccessResult(assignedResult.NormalizedPng);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            lastError = ex;
                            ReportStatus(onStatus, "Rescue candidate #" + (i + 1) + " failed: " + ex.GetType().Name + " - " + ex.Message);
                        }
                    }
                }
                else
                {
                    sb.AppendLine("Primary HTML candidates failed and no additional external rescue candidates were available.");
                }
            }

            sb.AppendLine("Assignment failed: all candidates failed.");
            sb.AppendLine();

            if (hitAttemptLimit)
            {
                ReportStatus(onStatus, "Attempt limit reached.");
                return AssignmentAttemptResult.Fail("Reached assignment attempt limit (" + maxAttempts + ").");
            }

            return AssignmentAttemptResult.Fail(lastError != null ? lastError.Message : "All candidate downloads failed.");
        }

        private static async System.Threading.Tasks.Task<AssignmentExecutionResult> ExecuteNormalizeAndAssignAsync(
            PwDatabase database,
            PwEntry selectedEntry,
            byte[] sourceBytes,
            string typeAttribute,
            string iconUrl,
            string iconName,
            CancellationToken cancellationToken)
        {
            // Intentionally run normalization and icon assignment off the UI thread.
            // This avoids a historical KeePass UI hang observed during icon assignment.
            // Keep this workaround unless the underlying cause is verified to be fixed.
            return await System.Threading.Tasks.Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                byte[] normalizedPng = CandidatePreparation.Normalize(new FaviconCandidate
                {
                    TypeAttribute = typeAttribute,
                    IconUri = new Uri(iconUrl)
                }, sourceBytes, cancellationToken).PngBytes;

                cancellationToken.ThrowIfCancellationRequested();

                PwUuid assignedUuid;
                try
                {
                    assignedUuid = KeePassIconAssigner.AssignNormalizedPngToEntry(database, selectedEntry, normalizedPng, iconName);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("Assign failed: " + ex.Message, ex);
                }

                return new AssignmentExecutionResult
                {
                    NormalizedPng = normalizedPng,
                    AssignedUuid = assignedUuid
                };
            }, cancellationToken).ConfigureAwait(false);
        }

        private async System.Threading.Tasks.Task<AssignmentAttemptResult> ProcessAndroidAppIconExtractionAsync(
            PwEntry targetEntry,
            string packageName,
            CancellationToken cancellationToken,
            Action<string> onStatus,
            PwDatabase expectedDatabase,
            bool suppressEntrySelectionRefresh)
        {
            ReportStatus(onStatus, "Android app identifier detected: " + packageName);
            ReportStatus(onStatus, "Looking up Android app icon...");

            AndroidAppIconProvider.LookupResult lookup = await AndroidAppIconProvider
                .LookupAsync(packageName, cancellationToken)
                .ConfigureAwait(true);

            cancellationToken.ThrowIfCancellationRequested();
            if (lookup == null || !lookup.Success || lookup.IconBytes == null || lookup.IconBytes.Length == 0)
            {
                return AssignmentAttemptResult.Fail(lookup != null && !string.IsNullOrWhiteSpace(lookup.ErrorMessage)
                    ? lookup.ErrorMessage
                    : "Android app icon could not be retrieved.");
            }

            PwDatabase database = expectedDatabase ?? (host != null ? host.Database : null);
            if (database == null || !database.IsOpen)
            {
                return AssignmentAttemptResult.Fail("No open KeePass database.");
            }

            ReportStatus(onStatus, "Assigning normalized Android app icon...");
            string iconName = AutoNameIcons && System.Text.RegularExpressions.Regex.IsMatch(packageName, @"\A[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+\z")
                ? packageName
                : null;
            AssignmentExecutionResult assignedResult = await ExecuteAssignNormalizedPngAsync(
                database,
                targetEntry,
                lookup.IconBytes,
                iconName,
                cancellationToken).ConfigureAwait(true);

            if (!suppressEntrySelectionRefresh)
            {
                RefreshEntryListIcons(targetEntry);
            }

            ReportStatus(onStatus, "Android app icon assigned.");
            return AssignmentAttemptResult.SuccessResult(assignedResult.NormalizedPng);
        }

        private static async System.Threading.Tasks.Task<AssignmentExecutionResult> ExecuteAssignNormalizedPngAsync(
            PwDatabase database,
            PwEntry selectedEntry,
            byte[] normalizedPng,
            string iconName,
            CancellationToken cancellationToken)
        {
            return await System.Threading.Tasks.Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (normalizedPng == null || normalizedPng.Length == 0)
                {
                    throw new InvalidOperationException("Normalized Android app icon is empty.");
                }

                PwUuid assignedUuid = KeePassIconAssigner.AssignNormalizedPngToEntry(database, selectedEntry, normalizedPng, iconName);
                cancellationToken.ThrowIfCancellationRequested();
                return new AssignmentExecutionResult
                {
                    NormalizedPng = normalizedPng,
                    AssignedUuid = assignedUuid
                };
            }, cancellationToken).ConfigureAwait(false);
        }

        private static bool ShouldAttemptExternalRescue(bool attemptedHtmlCandidate, Uri pageUri)
        {
            return attemptedHtmlCandidate && pageUri != null;
        }

        private sealed class AssignmentExecutionResult
        {
            public byte[] NormalizedPng { get; set; }
            public PwUuid AssignedUuid { get; set; }
        }

        private static bool ShouldAttemptPostAssignmentRescue(bool attemptedHtmlCandidate, Uri pageUri, FaviconCandidate assignedCandidate, int highestFailedScoreBeforeAssignment)
        {
            if (!ShouldAttemptExternalRescue(attemptedHtmlCandidate, pageUri))
            {
                return false;
            }

            if (assignedCandidate == null)
            {
                return false;
            }

            bool assignedLooksTinyOrUnknown = !assignedCandidate.BestSize.HasValue
                || Math.Max(assignedCandidate.BestSize.Value.Width, assignedCandidate.BestSize.Value.Height) <= 32;

            if (!assignedLooksTinyOrUnknown)
            {
                return false;
            }

            return highestFailedScoreBeforeAssignment > assignedCandidate.Score;
        }

        private async System.Threading.Tasks.Task<List<FaviconCandidate>> TryDiscoverExternalRescueCandidatesAsync(Uri pageUri, CancellationToken cancellationToken, StringBuilder sb, Action<string> onStatus)
        {
            if (pageUri == null)
            {
                return new List<FaviconCandidate>();
            }

            try
            {
                using (CancellationTokenSource timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
                {
                    List<FaviconCandidate> externalCandidates = await workflows.DiscoverRescue(pageUri, cts.Token)
                        .ConfigureAwait(false);

                    return externalCandidates ?? new List<FaviconCandidate>();
                }
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sb.AppendLine("External rescue discovery timed out.");
                ReportStatus(onStatus, "Rescue discovery timed out.");
                return new List<FaviconCandidate>();
            }
            catch (Exception ex)
            {
                sb.AppendLine("External rescue discovery failed: " + ex.Message);
                ReportStatus(onStatus, "Rescue discovery failed.");
                return new List<FaviconCandidate>();
            }
        }

        private static void ReportStatus(Action<string> onStatus, string line)
        {
            if (onStatus != null && !string.IsNullOrWhiteSpace(line))
            {
                onStatus(line);
            }
        }

        private static List<FaviconCandidate> BuildMergedRescueChain(IReadOnlyList<FaviconCandidate> currentCandidates, IReadOnlyList<FaviconCandidate> rescueCandidates, ISet<string> attemptedUrls)
        {
            IEnumerable<FaviconCandidate> merged = EnumerateCandidates(currentCandidates)
                .Concat(EnumerateCandidates(rescueCandidates));

            return merged
                .Where(c => c != null && c.IconUri != null)
                .GroupBy(c => c.IconUri.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(c => c.Score).First())
                .OrderByDescending(c => c.Score)
                .ThenBy(c => c.IconUri.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
                .Where(c => attemptedUrls == null || !attemptedUrls.Contains(c.IconUri.AbsoluteUri))
                .ToList();
        }

        private static IEnumerable<FaviconCandidate> EnumerateCandidates(IReadOnlyList<FaviconCandidate> candidates)
        {
            return candidates ?? Enumerable.Empty<FaviconCandidate>();
        }

        private static bool IsHtmlCandidate(FaviconCandidate candidate)
        {
            return candidate != null
                && string.Equals(candidate.Source, "html-link", StringComparison.OrdinalIgnoreCase);
        }

        private void RefreshEntryListIcons(PwEntry selectedEntry)
        {
            if (workflows.RefreshIcons != null)
            {
                workflows.RefreshIcons(selectedEntry);
                return;
            }
            if (host == null || host.MainWindow == null)
            {
                return;
            }

            try
            {
                var mainWindow = host.MainWindow;
                var activeDocument = mainWindow.DocumentManager != null ? mainWindow.DocumentManager.ActiveDocument : null;
                PwGroup selectedGroup = mainWindow.GetSelectedGroup();
                PwGroup entrySourceGroup = selectedEntry != null ? selectedEntry.ParentGroup : null;
                if (entrySourceGroup == null)
                {
                    entrySourceGroup = selectedGroup;
                }

                if (activeDocument != null)
                {
                    mainWindow.UpdateUI(false, activeDocument, true, selectedGroup, true, entrySourceGroup, true);
                }

                MethodInfo updateImageLists = mainWindow.GetType().GetMethod(
                    "UpdateImageLists",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(bool) },
                    null);
                if (updateImageLists != null)
                {
                    updateImageLists.Invoke(mainWindow, new object[] { true });
                }

                mainWindow.RefreshEntriesList();

                MethodInfo selectEntry = mainWindow.GetType().GetMethod(
                    "SelectEntry",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(PwEntry), typeof(bool), typeof(bool), typeof(bool), typeof(bool) },
                    null);
                if (selectEntry != null && selectedEntry != null)
                {
                    selectEntry.Invoke(mainWindow, new object[] { selectedEntry, true, false, true, true });
                }
            }
            catch
            {
                host.MainWindow.RefreshEntriesList();
            }
        }

        private static bool IsUnsupportedForAssignment(FaviconCandidate candidate)
        {
            if (candidate == null)
            {
                return true;
            }

            string type = candidate.TypeAttribute;
            if (!string.IsNullOrWhiteSpace(type) && type.IndexOf("image/avif", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            string url = candidate.IconUri != null ? candidate.IconUri.AbsoluteUri : string.Empty;
            return !string.IsNullOrWhiteSpace(url) && url.EndsWith(".avif", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLikelySvgCandidate(FaviconCandidate candidate, byte[] sourceBytes)
        {
            if (candidate != null && !string.IsNullOrWhiteSpace(candidate.TypeAttribute) &&
                candidate.TypeAttribute.IndexOf("svg", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (candidate != null && candidate.IconUri != null &&
                candidate.IconUri.AbsoluteUri.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (sourceBytes == null || sourceBytes.Length == 0)
            {
                return false;
            }

            int count = Math.Min(sourceBytes.Length, 512);
            string prefix = Encoding.UTF8.GetString(sourceBytes, 0, count);
            return prefix.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string FormatCandidate(FaviconCandidate candidate)
        {
            string size = candidate.BestSize.HasValue
                ? candidate.BestSize.Value.Width + "x" + candidate.BestSize.Value.Height
                : "unknown";

            string mimeType = string.IsNullOrWhiteSpace(candidate.TypeAttribute)
                ? "(none)"
                : candidate.TypeAttribute;

            return "score=" + candidate.Score
                + ", source='" + (string.IsNullOrWhiteSpace(candidate.Source) ? "unknown" : candidate.Source) + "'"
                + ", rel='" + candidate.RelAttribute + "'"
                + ", type='" + mimeType + "'"
                + ", size=" + size
                + ", url=" + candidate.IconUri;
        }

        private bool TryGetDirectImageUrl(string url, out Uri directImageUri)
        {
            directImageUri = null;

            try
            {
                if (string.IsNullOrWhiteSpace(url))
                {
                    return false;
                }

                // Create URI to parse the URL
                Uri uri = new Uri(url);
                // Get the absolute URL in lowercase for comparison
                string absolute = uri.AbsoluteUri.ToLowerInvariant();

                // Check if URL ends with a supported image extension (before query string)
                // This matches the same extensions defined in FaviconDiscoveryPreferences
                foreach (string ext in FaviconDiscoveryPreferences.SupportedImageExtensions)
                {
                    if (absolute.EndsWith(ext))
                    {
                        directImageUri = uri;
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                // If URL parsing fails, it's not a direct image URL
                return false;
            }
        }

        private sealed class AssignmentAttemptResult
        {
            public bool Success { get; private set; }
            public string FailureReason { get; private set; }
            public byte[] AssignedIconPngBytes { get; private set; }
            public string WarningMessage { get; private set; }

            private AssignmentAttemptResult()
            {
            }

            public static AssignmentAttemptResult SuccessResult(byte[] assignedIconPngBytes, string warningMessage = null)
            {
                return new AssignmentAttemptResult
                {
                    Success = true,
                    AssignedIconPngBytes = assignedIconPngBytes,
                    WarningMessage = warningMessage
                };
            }

            public static AssignmentAttemptResult Fail(string failureReason)
            {
                return new AssignmentAttemptResult
                {
                    Success = false,
                    FailureReason = failureReason
                };
            }
        }

        private sealed class PromptDialog : Form
        {
            private readonly TextBox urlTextBox;
            public string PromptedUrl { get; private set; }

            public PromptDialog()
            {
                Text = "Extract Favicon";
                Width = 430;
                Height = 160;
                StartPosition = FormStartPosition.CenterParent;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;

                Label promptLabel = new Label
                {
                    Text = "The selected entry has no URL. Please provide one to fetch icon:",
                    AutoSize = true,
                    Location = new System.Drawing.Point(12, 12)
                };

                urlTextBox = new TextBox
                {
                    Text = "https://example.com",
                    ForeColor = System.Drawing.SystemColors.GrayText,
                    Location = new System.Drawing.Point(12, 36),
                    Width = 360,
                    Height = 20
                };

                urlTextBox.GotFocus += (s, e) =>
                {
                    if (urlTextBox.Text == "https://example.com" && urlTextBox.ForeColor == System.Drawing.SystemColors.GrayText)
                    {
                        urlTextBox.Text = string.Empty;
                        urlTextBox.ForeColor = System.Drawing.SystemColors.WindowText;
                    }
                };

                urlTextBox.LostFocus += (s, e) =>
                {
                    if (string.IsNullOrWhiteSpace(urlTextBox.Text))
                    {
                        urlTextBox.Text = "https://example.com";
                        urlTextBox.ForeColor = System.Drawing.SystemColors.GrayText;
                    }
                };

                Button okButton = new Button
                {
                    Text = "OK",
                    DialogResult = DialogResult.OK,
                    Location = new System.Drawing.Point(216, 72),
                    Width = 75
                };
                okButton.Click += (s, e) => OnOkClick();

                Button cancelButton = new Button
                {
                    Text = "Cancel",
                    DialogResult = DialogResult.Cancel,
                    Location = new System.Drawing.Point(297, 72),
                    Width = 75
                };

                Controls.Add(promptLabel);
                Controls.Add(urlTextBox);
                Controls.Add(okButton);
                Controls.Add(cancelButton);

                AcceptButton = okButton;
                CancelButton = cancelButton;
            }

            private void OnOkClick()
            {
                string input = urlTextBox.Text;
                if (input == "https://example.com" && urlTextBox.ForeColor == System.Drawing.SystemColors.GrayText)
                {
                    input = string.Empty;
                }
                PromptedUrl = input;
                DialogResult = DialogResult.OK;
                Close();
            }
        }

        private sealed class BulkDownloadConfirmationDialog : Form
        {
            private readonly IReadOnlyList<PwEntry> keyEntries;
            private readonly IReadOnlyList<PwEntry> anyBuiltInEntries;
            private readonly RadioButton keyOnlyRadio;
            private readonly RadioButton anyBuiltInRadio;
            private readonly Label countLabel;
            private readonly TextBox entriesTextBox;

            public bool ReplaceAnyKeePassBasedIcons { get; private set; }

            public BulkDownloadConfirmationDialog(IReadOnlyList<PwEntry> keyEntries, IReadOnlyList<PwEntry> anyBuiltInEntries)
            {
                this.keyEntries = keyEntries ?? Array.Empty<PwEntry>();
                this.anyBuiltInEntries = anyBuiltInEntries ?? Array.Empty<PwEntry>();

                Text = "Bulk Favicon Download";
                Width = 680;
                Height = 460;
                StartPosition = FormStartPosition.Manual;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;

                Label headingLabel = new Label
                {
                    Text = "Please select which icons to update",
                    Dock = DockStyle.Top,
                    Height = 30,
                    TextAlign = ContentAlignment.MiddleLeft
                };

                keyOnlyRadio = new RadioButton
                {
                    Text = "Replace default 'Key' icons only",
                    AutoSize = true,
                    Checked = true,
                    Margin = new Padding(0, 2, 0, 2)
                };
                keyOnlyRadio.CheckedChanged += (_, __) => RefreshEntryList();

                anyBuiltInRadio = new RadioButton
                {
                    Text = "Replace any KeePass based icons",
                    AutoSize = true,
                    Margin = new Padding(0, 2, 0, 2)
                };
                anyBuiltInRadio.CheckedChanged += (_, __) => RefreshEntryList();

                Label warningLabel = new Label
                {
                    Text = "May replace intentionally selected built-in icons.",
                    AutoSize = true,
                    ForeColor = SystemColors.GrayText,
                    Margin = new Padding(18, 0, 0, 6)
                };

                FlowLayoutPanel optionsPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Top,
                    Height = 70,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoScroll = false,
                    Margin = new Padding(0)
                };
                optionsPanel.Controls.Add(keyOnlyRadio);
                optionsPanel.Controls.Add(anyBuiltInRadio);
                optionsPanel.Controls.Add(warningLabel);

                countLabel = new Label
                {
                    Dock = DockStyle.Top,
                    Height = 28,
                    ForeColor = SystemColors.GrayText,
                    Padding = new Padding(0, 6, 0, 6),
                    TextAlign = ContentAlignment.MiddleLeft
                };

                Label listCaptionLabel = new Label
                {
                    Text = "We will now search favicons for these entries:",
                    Dock = DockStyle.Top,
                    Height = 24,
                    TextAlign = ContentAlignment.MiddleLeft
                };

                entriesTextBox = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    WordWrap = false,
                    Dock = DockStyle.Fill
                };

                Button okButton = new Button
                {
                    Text = "Start",
                    Width = 100
                };
                okButton.Click += (_, __) => OnStartClick();

                Button cancelButton = new Button
                {
                    Text = "Cancel",
                    DialogResult = DialogResult.Cancel,
                    Width = 100
                };

                FlowLayoutPanel buttonPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Bottom,
                    FlowDirection = FlowDirection.RightToLeft,
                    Height = 40,
                    Padding = new Padding(8, 6, 8, 6)
                };

                buttonPanel.Controls.Add(cancelButton);
                buttonPanel.Controls.Add(okButton);

                Panel contentPanel = new Panel
                {
                    Dock = DockStyle.Fill,
                    Padding = new Padding(8, 8, 8, 0)
                };

                Panel separatorPanel = new Panel
                {
                    Dock = DockStyle.Bottom,
                    Height = 1,
                    BackColor = Color.LightGray
                };

                contentPanel.Controls.Add(entriesTextBox);
                contentPanel.Controls.Add(listCaptionLabel);
                contentPanel.Controls.Add(countLabel);
                contentPanel.Controls.Add(optionsPanel);
                contentPanel.Controls.Add(headingLabel);
                contentPanel.Controls.Add(separatorPanel);

                Controls.Add(contentPanel);
                Controls.Add(buttonPanel);

                AcceptButton = okButton;
                CancelButton = cancelButton;

                RefreshEntryList();
            }

            public void PositionNearOwner(Form owner)
            {
                if (owner == null)
                {
                    StartPosition = FormStartPosition.CenterScreen;
                    return;
                }

                int x = owner.Left + ((owner.Width - Width) / 2);
                int y = owner.Top + ((owner.Height - Height) / 2);

                if (x < 0) x = 0;
                if (y < 0) y = 0;

                Location = new Point(x, y);
            }

            private static string BuildEntriesText(IReadOnlyList<PwEntry> entries)
            {
                if (entries == null || entries.Count == 0)
                {
                    return "(No entries)";
                }

                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < entries.Count; i++)
                {
                    PwEntry entry = entries[i];
                    if (entry == null)
                    {
                        continue;
                    }

                    string title = entry.Strings.ReadSafe(PwDefs.TitleField);
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = "(untitled)";
                    }

                    string url = entry.Strings.ReadSafe(PwDefs.UrlField);
                    sb.Append(i + 1);
                    sb.Append(". ");
                    sb.Append(title);
                    sb.Append("  |  ");
                    sb.Append(url);
                    sb.AppendLine();
                }

                return sb.ToString();
            }

            private void OnStartClick()
            {
                ReplaceAnyKeePassBasedIcons = anyBuiltInRadio.Checked;
                DialogResult = DialogResult.OK;
                Close();
            }

            private IReadOnlyList<PwEntry> GetActiveEntries()
            {
                return anyBuiltInRadio.Checked ? anyBuiltInEntries : keyEntries;
            }

            private void RefreshEntryList()
            {
                IReadOnlyList<PwEntry> entries = GetActiveEntries();
                string modeText = anyBuiltInRadio.Checked ? "Replace any KeePass based icons" : "Replace default 'Key' icons only";
                countLabel.Text = string.Format("Mode: {0}  |  Entries: {1}", modeText, entries.Count);
                entriesTextBox.Text = BuildEntriesText(entries);
            }
        }

        private sealed class ExtractionStatusForm : Form
        {
            private const int MaxOutputCharacters = 5000;

            private readonly TextBox outputTextBox;
            private readonly RoundedPictureBox iconPreviewBox;
            private readonly Label iconSizeLabel;
            private readonly Button cancelButton;
            private readonly Button retryButton;
            private readonly Button closeButton;
            private readonly Button chooseButton;
            private readonly ProgressBar extractionProgressBar;
            private readonly ContextMenuStrip outputContextMenu;
            private readonly System.Windows.Forms.Timer closeCountdownTimer;
            private Action cancelAction;
            private Action retryAction;
            private Action chooseAction;
            private int countdownSeconds;
            private bool isInProgress;
            private bool isOutputContextMenuOpen;
            private bool pendingAutoClose;

            public ExtractionStatusForm()
            {
                Text = "Favicon Extractor";
                Width = 620;
                Height = 300;
                StartPosition = FormStartPosition.Manual;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;

                outputTextBox = new TextBox();
                outputTextBox.Multiline = true;
                outputTextBox.ReadOnly = true;
                outputTextBox.ScrollBars = ScrollBars.Vertical;
                outputTextBox.WordWrap = true;
                outputTextBox.Dock = DockStyle.Fill;

                outputContextMenu = new ContextMenuStrip();
                ToolStripMenuItem copyMenuItem = new ToolStripMenuItem("Copy");
                copyMenuItem.Click += (_, __) =>
                {
                    if (!string.IsNullOrEmpty(outputTextBox.SelectedText))
                    {
                        Clipboard.SetText(outputTextBox.SelectedText);
                    }
                };

                ToolStripMenuItem selectAllMenuItem = new ToolStripMenuItem("Select All");
                selectAllMenuItem.Click += (_, __) => outputTextBox.SelectAll();

                outputContextMenu.Items.Add(copyMenuItem);
                outputContextMenu.Items.Add(selectAllMenuItem);
                outputContextMenu.Opening += (_, __) => isOutputContextMenuOpen = true;
                outputContextMenu.Closed += (_, __) =>
                {
                    isOutputContextMenuOpen = false;
                    TryCompletePendingAutoClose();
                };

                outputTextBox.ContextMenuStrip = outputContextMenu;

                iconPreviewBox = new RoundedPictureBox();
                iconPreviewBox.Width = 72;
                iconPreviewBox.Height = 72;
                iconPreviewBox.SizeMode = PictureBoxSizeMode.Zoom;
                iconPreviewBox.Margin = new Padding(0);

                iconSizeLabel = new Label();
                iconSizeLabel.Text = string.Empty;
                iconSizeLabel.TextAlign = ContentAlignment.MiddleCenter;
                iconSizeLabel.AutoSize = false;
                iconSizeLabel.Height = 20;
                iconSizeLabel.Dock = DockStyle.Fill;
                iconSizeLabel.Margin = new Padding(0);

                TableLayoutPanel contentPanel = new TableLayoutPanel();
                contentPanel.Dock = DockStyle.Fill;
                contentPanel.Padding = new Padding(8, 8, 8, 0);
                contentPanel.ColumnCount = 2;
                contentPanel.RowCount = 1;
                contentPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80f));
                contentPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                contentPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

                // Do not dock the preview so it can be centered within the left column
                iconPreviewBox.Dock = DockStyle.None;
                iconPreviewBox.Anchor = AnchorStyles.None;
                outputTextBox.Dock = DockStyle.Fill;

                TableLayoutPanel leftPanel = new TableLayoutPanel();
                leftPanel.RowCount = 3;
                leftPanel.ColumnCount = 1;
                leftPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                leftPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 72f));
                leftPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 20f));
                leftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
                leftPanel.Dock = DockStyle.Fill;
                leftPanel.Controls.Add(iconPreviewBox, 0, 0);
                leftPanel.Controls.Add(iconSizeLabel, 0, 1);
                iconPreviewBox.Anchor = AnchorStyles.None;
                iconSizeLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                contentPanel.Controls.Add(leftPanel, 0, 0);
                contentPanel.Controls.Add(outputTextBox, 1, 0);

                FlowLayoutPanel buttonPanel = new FlowLayoutPanel();
                buttonPanel.Dock = DockStyle.Bottom;
                buttonPanel.FlowDirection = FlowDirection.RightToLeft;
                buttonPanel.Height = 40;
                buttonPanel.AutoSize = true;
                buttonPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                buttonPanel.Padding = new Padding(8, 6, 8, 6);

                closeButton = new Button();
                closeButton.Text = "OK";
                closeButton.Width = 100;
                closeButton.Enabled = false;
                closeButton.Click += (_, __) => Close();

                cancelButton = new Button();
                cancelButton.Text = "Cancel";
                cancelButton.Width = 100;
                cancelButton.Click += OnCancelClick;

                retryButton = new Button();
                retryButton.Text = "Retry";
                retryButton.Width = 100;
                retryButton.Visible = false;
                retryButton.Enabled = false;
                retryButton.Click += OnRetryClick;

                chooseButton = new Button();
                chooseButton.Text = "Look for other icons…";
                chooseButton.AutoSize = true;
                chooseButton.Visible = false;
                chooseButton.Enabled = false;
                chooseButton.Click += (_, __) =>
                {
                    CancelAutoCloseCountdown();
                    Action action = chooseAction;
                    if (action != null) action();
                };

                buttonPanel.Controls.Add(closeButton);
                buttonPanel.Controls.Add(retryButton);
                buttonPanel.Controls.Add(chooseButton);
                buttonPanel.Controls.Add(cancelButton);

                closeCountdownTimer = new System.Windows.Forms.Timer();
                closeCountdownTimer.Interval = 1000;
                closeCountdownTimer.Tick += OnCloseCountdownTick;
                isInProgress = true;

                extractionProgressBar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee,
                    MarqueeAnimationSpeed = 30, TabStop = false };
                var loadingPanel = new Panel { Dock = DockStyle.Bottom, Height = 12, Padding = new Padding(8, 2, 8, 4) };
                loadingPanel.Controls.Add(extractionProgressBar);
                Controls.Add(contentPanel);
                Controls.Add(loadingPanel);
                Controls.Add(buttonPanel);

                WireAutoCloseCancellationOnClick(this);
            }

            public void SetAssignedIconPreview(byte[] pngBytes)
            {
                if (pngBytes == null || pngBytes.Length == 0 || IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<byte[]>(SetAssignedIconPreview), pngBytes);
                    return;
                }

                Image previous = iconPreviewBox.Image;
                Size? newSize = null;
                using (MemoryStream ms = new MemoryStream(pngBytes))
                using (Image source = Image.FromStream(ms))
                {
                    iconPreviewBox.Image = new Bitmap(source);
                    newSize = source?.Size;
                }

                if (previous != null)
                {
                    previous.Dispose();
                }

                // Update size label
                if (newSize.HasValue)
                {
                    iconSizeLabel.Text = newSize.Value.Width + " x " + newSize.Value.Height;
                }
                else
                {
                    iconSizeLabel.Text = string.Empty;
                }
            }

            public void AttachCancelAction(Action action)
            {
                cancelAction = action;
            }

            public void AttachRetryAction(Action action)
            {
                retryAction = action;
            }

            public void AttachChooseAction(Action action)
            {
                if (IsDisposed) return;
                chooseAction = action;
                chooseButton.Enabled = action != null;
            }

            public void SetIconSearchVisible(bool visible)
            {
                chooseButton.Visible = visible;
            }

            public void BeginProgress()
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(BeginProgress));
                    return;
                }

                closeCountdownTimer.Stop();
                outputTextBox.Clear();
                chooseAction = null;
                chooseButton.Enabled = false;
                ClearPreviewImage();
                extractionProgressBar.MarqueeAnimationSpeed = 30;
                extractionProgressBar.Visible = true;
                pendingAutoClose = false;
                isOutputContextMenuOpen = false;
                cancelButton.Enabled = true;
                closeButton.Text = "OK";
                closeButton.Enabled = false;
                retryButton.Visible = false;
                retryButton.Enabled = false;
                isInProgress = true;
            }

            public void PositionNearOwner(Form owner)
            {
                if (owner == null)
                {
                    StartPosition = FormStartPosition.CenterScreen;
                    return;
                }

                int x = owner.Left + ((owner.Width - Width) / 2);
                int y = owner.Top + ((owner.Height - Height) / 2);

                if (x < 0) x = 0;
                if (y < 0) y = 0;

                Location = new System.Drawing.Point(x, y);
            }

            public void AppendLineSafe(string line)
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<string>(AppendLineSafe), line);
                    return;
                }

                outputTextBox.AppendText(line + Environment.NewLine);
                TrimOutputIfNeeded();
            }

            private void TrimOutputIfNeeded()
            {
                string text = outputTextBox.Text;
                if (string.IsNullOrEmpty(text) || text.Length <= MaxOutputCharacters)
                {
                    return;
                }

                outputTextBox.Text = text.Substring(text.Length - MaxOutputCharacters, MaxOutputCharacters);
                outputTextBox.SelectionStart = outputTextBox.TextLength;
                outputTextBox.ScrollToCaret();
            }

            public void MarkCompletedWithCountdown(int seconds)
            {
                if (seconds < 0) seconds = 0;

                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<int>(MarkCompletedWithCountdown), seconds);
                    return;
                }

                cancelButton.Enabled = false;
                closeButton.Enabled = true;
                isInProgress = false;

                countdownSeconds = seconds;
                extractionProgressBar.MarqueeAnimationSpeed = 0;
                extractionProgressBar.Visible = false;
                UpdateCloseButtonCountdownText();

                if (countdownSeconds == 0)
                {
                    Close();
                    return;
                }

                closeCountdownTimer.Start();
            }

            public void MarkCompleted()
            {
                SetTerminalWithoutAutoClose(false);
            }

            public void MarkFailed()
            {
                SetTerminalWithoutAutoClose(true);
            }

            public void MarkCanceled()
            {
                SetTerminalWithoutAutoClose(false);
            }

            private void SetTerminalWithoutAutoClose(bool showRetry)
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action<bool>(SetTerminalWithoutAutoClose), showRetry);
                    return;
                }

                closeCountdownTimer.Stop();
                cancelButton.Enabled = false;
                closeButton.Text = "OK";
                closeButton.Enabled = true;
                retryButton.Visible = showRetry;
                retryButton.Enabled = showRetry;
                isInProgress = false;
                extractionProgressBar.MarqueeAnimationSpeed = 0;
                extractionProgressBar.Visible = false;
            }

            private void OnCancelClick(object sender, EventArgs e)
            {
                cancelButton.Enabled = false;
                AppendLineSafe("Cancel requested...");
                Action action = cancelAction;
                if (action != null)
                {
                    action();
                }
            }

            private void OnRetryClick(object sender, EventArgs e)
            {
                retryButton.Enabled = false;
                Action action = retryAction;
                if (action != null)
                {
                    action();
                }
            }

            private void OnCloseCountdownTick(object sender, EventArgs e)
            {
                countdownSeconds--;
                if (countdownSeconds <= 0)
                {
                    closeCountdownTimer.Stop();
                    if (isOutputContextMenuOpen)
                    {
                        pendingAutoClose = true;
                        closeButton.Text = "OK";
                        return;
                    }

                    Close();
                    return;
                }

                UpdateCloseButtonCountdownText();
            }

            private void OnAnyControlMouseDown(object sender, MouseEventArgs e)
            {
                CancelAutoCloseCountdown();
            }

            private void CancelAutoCloseCountdown()
            {
                if (IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(CancelAutoCloseCountdown));
                    return;
                }

                if (!closeCountdownTimer.Enabled && !pendingAutoClose && countdownSeconds <= 0)
                {
                    return;
                }

                closeCountdownTimer.Stop();
                pendingAutoClose = false;
                countdownSeconds = 0;
                UpdateCloseButtonCountdownText();
            }

            private void UpdateCloseButtonCountdownText()
            {
                closeButton.Text = countdownSeconds > 0
                    ? "OK (" + countdownSeconds + ")"
                    : "OK";
            }

            private void TryCompletePendingAutoClose()
            {
                if (!pendingAutoClose || IsDisposed)
                {
                    return;
                }

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(TryCompletePendingAutoClose));
                    return;
                }

                if (isOutputContextMenuOpen)
                {
                    return;
                }

                pendingAutoClose = false;
                Close();
            }

            private void WireAutoCloseCancellationOnClick(Control root)
            {
                if (root == null)
                {
                    return;
                }

                root.MouseDown += OnAnyControlMouseDown;
                foreach (Control child in root.Controls)
                {
                    WireAutoCloseCancellationOnClick(child);
                }
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (!isInProgress) CancelAutoCloseCountdown();
                if (keyData == Keys.Escape)
                {
                    if (cancelButton.Enabled)
                    {
                        OnCancelClick(this, EventArgs.Empty);
                    }
                    else if (closeButton.Enabled)
                    {
                        Close();
                    }

                    return true;
                }

                return base.ProcessCmdKey(ref msg, keyData);
            }

            protected override void OnFormClosing(FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing && isInProgress)
                {
                    if (cancelButton.Enabled)
                    {
                        OnCancelClick(this, EventArgs.Empty);
                    }

                    e.Cancel = true;
                    return;
                }

                base.OnFormClosing(e);
            }

            protected override void OnFormClosed(FormClosedEventArgs e)
            {
                closeCountdownTimer.Stop();
                ClearPreviewImage();

                base.OnFormClosed(e);
            }

            private void ClearPreviewImage()
            {
                Image image = iconPreviewBox.Image;
                if (image != null)
                {
                    iconPreviewBox.Image = null;
                    image.Dispose();
                }

                // Clear size label as well
                try
                {
                    if (iconSizeLabel != null)
                    {
                        iconSizeLabel.Text = string.Empty;
                    }
                }
                catch
                {
                    // ignore UI clear errors
                }
            }
        }

        internal sealed class OptionsForm : Form
        {
            private readonly TextBox output = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill
            };
            private readonly Button run = new Button { Text = "Run diagnostics", AutoSize = true };
            private CancellationTokenSource running;

            internal OptionsForm(bool enabled, Action<bool> save, int countdownSeconds, Action<int> saveCountdown,
                bool useExternalServices, Action<bool> saveExternalServices)
            {
                Text = "Favicon Extractor Options";
                StartPosition = FormStartPosition.CenterParent;
                ShowInTaskbar = false;
                MinimizeBox = false;
                AutoScaleMode = AutoScaleMode.Font;
                ClientSize = new Size(600, 340);
                MinimumSize = new Size(500, 280);
                Padding = new Padding(10);

                var tabs = new TabControl { Dock = DockStyle.Fill };
                var general = new TabPage("General") { Padding = new Padding(12), AutoScroll = true };
                var diagnostics = new TabPage("Diagnostics") { Padding = new Padding(8) };
                tabs.TabPages.Add(general);
                tabs.TabPages.Add(diagnostics);

                var naming = new CheckBox
                {
                    Text = "Automatically name new icons in all databases",
                    Checked = enabled, Dock = DockStyle.Top, AutoSize = true
                };
                var description = new Label
                {
                    Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0),
                    Text = "Uses the website hostname or Android package name. Existing icons keep their names."
                        + Environment.NewLine + Environment.NewLine
                        + "Named icons require KDBX 4.1. Turn this off before downloading icons if you need to keep an older database format."
                };
                var countdown = new NumericUpDown
                {
                    Minimum = 0, Maximum = MaxCloseCountdown, Value = countdownSeconds,
                    Width = 56, AccessibleName = "Icon found auto-close delay in seconds"
                };
                countdown.ValueChanged += (_, __) => saveCountdown((int)countdown.Value);
                var countdownRow = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
                countdownRow.Controls.Add(new Label
                {
                    AutoSize = true, Anchor = AnchorStyles.Left, Text = "Close the icon result after"
                });
                countdownRow.Controls.Add(countdown);
                countdownRow.Controls.Add(new Label
                {
                    AutoSize = true, Anchor = AnchorStyles.Left, Text = "seconds (0 keeps it open)"
                });

                var externalServices = new CheckBox
                {
                    Text = "Use external favicon services",
                    Checked = useExternalServices, Dock = DockStyle.Bottom, AutoSize = true
                };
                externalServices.CheckedChanged += (_, __) => saveExternalServices(externalServices.Checked);
                general.Controls.Add(description);
                general.Controls.Add(externalServices);
                general.Controls.Add(countdownRow);
                general.Controls.Add(naming);

                var status = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
                void UpdateStatus()
                {
                    status.Text = "Automatic icon naming is " + (naming.Checked ? "enabled." : "disabled.");
                }
                UpdateStatus();
                naming.CheckedChanged += (_, __) =>
                {
                    save(naming.Checked);
                    UpdateStatus();
                };

                var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
                toolbar.Controls.Add(run);
                toolbar.Controls.Add(status);
                diagnostics.Controls.Add(output);
                diagnostics.Controls.Add(toolbar);
                run.Click += RunDiagnostics;
                FormClosed += (_, __) => running?.Cancel();

                var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
                var projectInfo = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left, WrapContents = false };
                var version = typeof(FaviconExtractorExt).Assembly.GetName().Version;
                projectInfo.Controls.Add(new Label { AutoSize = true, Text = "Version " + version });
                const string projectUrl = "https://github.com/zeynelozturk/KeepassFaviconExtractor";
                projectInfo.Controls.Add(CreateProjectLink("GitHub", projectUrl));
                projectInfo.Controls.Add(CreateProjectLink("Report an Issue", projectUrl + "/issues/new"));

                var actions = new FlowLayoutPanel
                {
                    AutoSize = true, Anchor = AnchorStyles.Right, FlowDirection = FlowDirection.RightToLeft,
                    WrapContents = false
                };
                actions.Controls.Add(close);
                actions.Controls.Add(new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = "Changes apply immediately." });

                var footer = new TableLayoutPanel
                {
                    Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 6, 0, 0),
                    ColumnCount = 2, RowCount = 1
                };
                footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                footer.Controls.Add(projectInfo, 0, 0);
                footer.Controls.Add(actions, 1, 0);
                CancelButton = close;
                Controls.Add(tabs);
                Controls.Add(footer);
            }

            private static LinkLabel CreateProjectLink(string text, string url)
            {
                var link = new LinkLabel { AutoSize = true, Text = text };
                link.LinkClicked += (_, __) => WinUtil.OpenUrl(url, null, false);
                return link;
            }

            private async void RunDiagnostics(object sender, EventArgs e)
            {
                run.Enabled = false;
                output.Clear();
                using (var source = new CancellationTokenSource())
                {
                    running = source;
                    var token = source.Token;
                    void Append(string line)
                    {
                        if (!token.IsCancellationRequested && !IsDisposed)
                            output.AppendText(line + Environment.NewLine);
                    }

                    try
                    {
                        IProgress<string> progress = new Progress<string>(Append);
                        await FallbackDiagnosticsService.RunAsync(token, progress.Report);
                        token.ThrowIfCancellationRequested();
                        const string package = "com.google.android.youtube";
                        Append(string.Empty);
                        Append("Testing Android app icon lookup for " + package + "...");
                        var result = await AndroidAppIconProvider.LookupAsync(package, token);
                        Append(result != null && result.Success ? "Android app icon lookup succeeded."
                            : "Android app icon lookup failed: " + (string.IsNullOrWhiteSpace(result?.ErrorMessage)
                                ? "No icon was returned." : result.ErrorMessage));
                        Append("Diagnostics completed.");
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        Append("Diagnostics failed: " + ex.Message);
                    }
                    finally
                    {
                        running = null;
                        if (!IsDisposed) run.Enabled = true;
                    }
                }
            }
        }
    }
}
