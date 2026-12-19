using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FaviconExtractor
{
    internal sealed class IconChooserForm : Form
    {
        private readonly ListView candidates;
        private readonly ComboBox sortOrder;
        private readonly ContextMenuStrip resultMenu;
        private readonly ImageList thumbnails;
        private readonly PictureBox currentPreview;
        private readonly PictureBox selectedPreview;
        private readonly Label details;
        private readonly Label status;
        private readonly ProgressBar searchProgressBar;
        private readonly Button useButton;
        private readonly Button cancelButton;
        private readonly string currentKey;
        private readonly List<PreparedIcon> results = new List<PreparedIcon>();
        private readonly List<Image> thumbnailImages = new List<Image>();
        private readonly TaskCompletionSource<PreparedIcon> completion = new TaskCompletionSource<PreparedIcon>(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool applying;
        private readonly Size savedSize;
        private Size openingSize;

        public Task<PreparedIcon> Completion { get { return completion.Task; } }
        public Size? ResizedWindowSize
        {
            get
            {
                Size normalSize = WindowState == FormWindowState.Normal ? Size : RestoreBounds.Size;
                return normalSize != openingSize && normalSize.Width > 0 && normalSize.Height > 0
                    ? (Size?)normalSize : null;
            }
        }

        // The form owns all preview images; results contain only bytes and metadata.
        public IconChooserForm(string title, Image currentImage, string currentContentKey, Size savedSize = default(Size))
        {
            currentKey = currentContentKey;
            this.savedSize = savedSize;
            Text = "Choose another icon";
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(760, 566);
            MinimumSize = new Size(650, 606);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2, RowCount = 5 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var heading = new Label { Text = string.IsNullOrWhiteSpace(title) ? "(untitled)" : title, Dock = DockStyle.Fill, AutoEllipsis = true };
            layout.Controls.Add(heading, 0, 0);
            layout.SetColumnSpan(heading, 2);

            var sortControls = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left, Margin = Padding.Empty, ColumnCount = 2, RowCount = 1,
                TabIndex = 0
            };
            sortControls.Controls.Add(new Label
            {
                Text = "Sort by", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 0
            }, 0, 0);
            sortOrder = new ComboBox
            {
                AccessibleName = "Sort icons",
                Width = 140,
                DropDownStyle = ComboBoxStyle.DropDownList,
                TabIndex = 1
            };
            sortOrder.Items.AddRange(new[] { "Best match", "Largest first" });
            sortOrder.SelectedIndex = 0;
            sortControls.Controls.Add(sortOrder, 1, 0);
            layout.Controls.Add(sortControls, 0, 1);

            thumbnails = new ImageList { ImageSize = new Size(32, 32), ColorDepth = ColorDepth.Depth32Bit };
            candidates = new ListView { Dock = DockStyle.Fill, View = View.LargeIcon, MultiSelect = false,
                HideSelection = false, LargeImageList = thumbnails, ShowItemToolTips = true, TabIndex = 1 };
            candidates.SelectedIndexChanged += (_, __) => UpdateSelection();
            candidates.ListViewItemSorter = Comparer<ListViewItem>.Create(CompareResults);
            sortOrder.SelectedIndexChanged += (_, __) => candidates.Sort();
            resultMenu = new ContextMenuStrip();
            var copySourceUrl = resultMenu.Items.Add("Copy source URL");
            copySourceUrl.Click += (_, __) =>
            {
                try
                {
                    Clipboard.SetText((string)copySourceUrl.Tag);
                }
                catch (ExternalException)
                {
                    SetStatus("Could not copy the source URL. Try again.");
                }
            };
            candidates.MouseUp += (_, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                ListViewItem item = candidates.GetItemAt(e.X, e.Y);
                if (item == null) return;
                copySourceUrl.Tag = results[item.ImageIndex].Candidate.IconUri.AbsoluteUri;
                resultMenu.Show(candidates, e.Location);
            };
            layout.Controls.Add(candidates, 0, 2);

            var previewViewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            var previews = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 7,
                Padding = new Padding(10, 0, 0, 0) };
            previews.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            previews.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
            previews.RowStyles.Add(new RowStyle(SizeType.Absolute, 134));
            previews.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            previews.RowStyles.Add(new RowStyle(SizeType.Absolute, 16));
            previews.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            previews.RowStyles.Add(new RowStyle(SizeType.Absolute, 134));
            previews.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            previews.Controls.Add(new Label { Text = "Current icon", AutoSize = true }, 0, 0);
            currentPreview = new RoundedPictureBox { SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(128, 128), Image = currentImage };
            previews.Controls.Add(currentPreview, 0, 1);
            previews.Controls.Add(new Label
            {
                Text = currentImage != null ? currentImage.Width + " × " + currentImage.Height + " px" : "",
                AutoSize = true
            }, 0, 2);
            previews.Controls.Add(new Label { Text = "Selected icon", AutoSize = true }, 0, 4);
            selectedPreview = new RoundedPictureBox { SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(128, 128) };
            previews.Controls.Add(selectedPreview, 0, 5);
            details = new Label { Dock = DockStyle.Fill, AutoSize = true };
            previews.Controls.Add(details, 0, 6);
            previewViewport.Controls.Add(previews);
            layout.Controls.Add(previewViewport, 1, 2);
            status = new Label { Text = "Searching for icons…", Dock = DockStyle.Fill };
            searchProgressBar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 30, TabStop = false, Margin = new Padding(0, 0, 0, 6) };
            var searchStatus = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
            searchStatus.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            searchStatus.RowStyles.Add(new RowStyle(SizeType.Absolute, 12));
            searchStatus.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            searchStatus.Controls.Add(searchProgressBar, 0, 0);
            searchStatus.Controls.Add(status, 0, 1);
            layout.Controls.Add(searchStatus, 0, 3);
            layout.SetColumnSpan(searchStatus, 2);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
            cancelButton = new Button { Text = "Cancel", AutoSize = true, TabIndex = 1 };
            cancelButton.Click += (_, __) => Close();
            useButton = new Button { Text = "&Use selected icon", AutoSize = true, Enabled = false, TabIndex = 0 };
            useButton.Click += (_, __) => ApplySelectedIcon();
            candidates.DoubleClick += (_, __) => ApplySelectedIcon();
            // Deliberately no AcceptButton: Enter while discovery is loading cannot apply an icon.
            CancelButton = cancelButton;
            buttons.Controls.Add(cancelButton);
            buttons.Controls.Add(useButton);
            layout.Controls.Add(buttons, 0, 4);
            layout.SetColumnSpan(buttons, 2);
            Controls.Add(layout);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Rectangle workArea = Screen.FromControl(Owner ?? this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, workArea.Width),
                Math.Min(MinimumSize.Height, workArea.Height));
            Size desiredSize = savedSize.Width > 0 && savedSize.Height > 0 ? savedSize : Size;
            Size = new Size(Math.Min(desiredSize.Width, workArea.Width),
                Math.Min(desiredSize.Height, workArea.Height));

            // Center the modeless window after WinForms has applied DPI scaling.
            if (Owner != null) CenterToParent();
            Location = new Point(
                Math.Max(workArea.Left, Math.Min(Left, workArea.Right - Width)),
                Math.Max(workArea.Top, Math.Min(Top, workArea.Bottom - Height)));
            openingSize = Size;
        }

        public void AddResult(PreparedIcon icon)
        {
            if (IsDisposed || applying) return;
            results.Add(icon);
            using (var stream = new MemoryStream(icon.PngBytes))
            using (var source = Image.FromStream(stream))
            {
                // ImageList may defer copying images until its native handle is created.
                // Retain originals for the full lifetime of the form.
                var preview = new Bitmap(source);
                thumbnailImages.Add(preview);
                thumbnails.Images.Add(preview);
            }
            bool inUse = icon.ContentKey == currentKey;
            string dimensions = icon.DecodedSize.HasValue
                ? "(" + icon.DecodedSize.Value.Width + "×" + icon.DecodedSize.Value.Height + ")"
                : "(vector / unknown)";
            var item = new ListViewItem(dimensions + Environment.NewLine +
                (inUse ? "Current icon · " : "") + icon.Candidate.Source, results.Count - 1);
            item.ToolTipText = icon.Candidate.Source + Environment.NewLine + dimensions +
                (inUse ? Environment.NewLine + "Current icon" : "") +
                Environment.NewLine + icon.Candidate.IconUri.AbsoluteUri;
            candidates.Items.Add(item);
            // Adding a result must never change selection or keyboard focus.
        }

        public void SetStatus(string text)
        {
            if (!IsDisposed && !applying) status.Text = text;
        }

        private int CompareResults(ListViewItem left, ListViewItem right)
        {
            if (sortOrder.SelectedIndex == 1)
            {
                int sizeOrder = GetUsableSize(results[right.ImageIndex]).CompareTo(
                    GetUsableSize(results[left.ImageIndex]));
                if (sizeOrder != 0) return sizeOrder;
            }

            return left.ImageIndex.CompareTo(right.ImageIndex);
        }

        private static int GetUsableSize(PreparedIcon icon)
        {
            Size? size = icon.DecodedSize;
            return size.HasValue ? Math.Min(size.Value.Width, size.Value.Height) : 0;
        }

        public void CompleteSearch(AlternativeIconSearchResult result)
        {
            if (IsDisposed || applying) return;
            StopSearchProgress();
            bool hasAlternative = results.Exists(r => r.ContentKey != currentKey);
            if (result.TimedOut || result.FailedSources > 0)
            {
                string reason = result.TimedOut ? "Search timed out." : "Some sources couldn’t be checked.";
                status.Text = hasAlternative
                    ? "Search incomplete. " + reason + " You can still choose an alternative."
                    : "Search incomplete. " + reason + " No alternative was found. Your current icon was kept.";
                return;
            }

            status.Text = hasAlternative
                ? "Select an alternative, then choose Use selected icon."
                : "No alternative icons found. Your current icon was kept.";
        }

        private void ApplySelectedIcon()
        {
            PreparedIcon selected = GetSelected();
            if (selected == null || selected.ContentKey == currentKey) return;
            applying = true;
            StopSearchProgress();
            useButton.Enabled = false;
            cancelButton.Enabled = false;
            candidates.Enabled = false;
            sortOrder.Enabled = false;
            status.Text = "Applying selected icon…";
            completion.TrySetResult(selected);
        }

        private PreparedIcon GetSelected()
        {
            return candidates.SelectedItems.Count == 1 ? results[candidates.SelectedItems[0].ImageIndex] : null;
        }

        public void StopSearchProgress()
        {
            if (IsDisposed) return;
            searchProgressBar.MarqueeAnimationSpeed = 0;
            searchProgressBar.Visible = false;
        }

        private void UpdateSelection()
        {
            var selected = GetSelected();
            Image old = selectedPreview.Image;
            selectedPreview.Image = null;
            if (old != null) old.Dispose();
            useButton.Enabled = selected != null && selected.ContentKey != currentKey && !applying;
            details.Text = "";
            if (selected == null) return;
            using (var stream = new MemoryStream(selected.PngBytes))
            using (var source = Image.FromStream(stream))
            {
                selectedPreview.Image = new Bitmap(source);
                details.Text = selected.Candidate.Source + Environment.NewLine +
                    (selected.DecodedSize.HasValue ? "Decoded source: " + selected.DecodedSize.Value.Width + " × " + selected.DecodedSize.Value.Height : "Source: vector / native size unavailable") +
                    Environment.NewLine + "Output: " + source.Width + " × " + source.Height +
                    (selected.ContentKey == currentKey ? Environment.NewLine + "Current icon" : "");
            }
        }

        // Lock/close and termination must be able to close even during an apply.
        public void Abort() { applying = false; Close(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (applying && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopSearchProgress();
            completion.TrySetResult(null);
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                resultMenu.Dispose();
                if (currentPreview.Image != null) { currentPreview.Image.Dispose(); currentPreview.Image = null; }
                if (selectedPreview.Image != null) { selectedPreview.Image.Dispose(); selectedPreview.Image = null; }
                thumbnails.Dispose();
                foreach (Image image in thumbnailImages) image.Dispose();
                thumbnailImages.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
