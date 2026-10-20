using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClipEditor
{
    public partial class Form1 : Form
    {
        private const int WmNcLeftButtonDown = 0x00A1;
        private const int HtCaption = 2;
        private const int ClipboardRetryCount = 5;
        private const int ClipboardRetryDelayMilliseconds = 60;
        private const int MaxClipboardHistoryEntries = 20;
        private const int ClipboardHistoryPreviewLength = 18;
        private const int ClipboardHistoryCloseSize = 18;
        private const int PreferredMinimumWindowWidth = 1050;
        private const int PreferredMinimumWindowHeight = 660;
        private const int WmClipboardUpdate = 0x031D;
        private const int WmHotKey = 0x0312;
        private const uint ModAlt = 0x0001;
        private const uint ModControl = 0x0002;
        private const uint ModShift = 0x0004;
        private const uint ModNoRepeat = 0x4000;
        private const int CopyAllHotKeyPrimaryId = 0x4301;
        private const int CopyAllHotKeySecondaryId = 0x4302;

        // “复制全部内容进剪切板”的两个全局快捷键，功能完全相同；
        // 其中一个被其他软件占用时，另一个仍然可用。想改键位只需改这里。
        private const uint CopyAllHotKeyPrimaryModifiers = ModNoRepeat;
        private const Keys CopyAllHotKeyPrimaryKey = Keys.F9;
        private const string CopyAllHotKeyPrimaryText = "F9";
        private const uint CopyAllHotKeySecondaryModifiers =
            ModControl | ModAlt | ModNoRepeat;
        private const Keys CopyAllHotKeySecondaryKey = Keys.C;
        private const string CopyAllHotKeySecondaryText = "Ctrl+Alt+C";

        // 热键在其他软件前台时触发，看不到标题栏提示，所以用系统提示音反馈；
        // 不想要声音就改成 false。
        private static readonly bool PlayCopyAllHotKeySound = true;
        private const string MultiValueSeparator = "&&&";
        private const string DeveloperStoreUrlEnglish =
            "https://store.steampowered.com/search?term=Alright+Peaches+Studio";
        private const string DeveloperStoreUrlChinese =
            "https://store.steampowered.com/search/?l=schinese&term=Alright+Peaches+Studio";
        private const string LatestVersionUrl =
            "https://github.com/AlrightPeachesStudio/ClipEditor";
        private const string RegistryPath =
            @"Software\Alright Peaches Studio\ClipEditor";
        private const string RegistryLanguageValueName = "UiLanguage";
        private const string RegistryModeValueName = "ProcessingMode";
        private const string RegistryClipboardWatchValueName =
            "ClipboardWatchMode";

        private bool useEnglish;
        private bool initializingPreferences;
        private bool clipboardListenerRegistered;
        private bool copyAllHotKeyPrimaryRegistered;
        private bool copyAllHotKeySecondaryRegistered;
        private bool changingHistorySelection;
        private bool normalizingEditorLineEndings;
        private uint programmaticClipboardSequenceNumber;
        private string lastClipboardHistoryText;
        private int nextClipboardHistoryNumber;
        private TabPage hoveredHistoryCloseTab;
        private TabPage pressedHistoryCloseTab;
        private readonly List<AutomaticProcessingStep>
            lockedAutomaticProcessingSteps =
                new List<AutomaticProcessingStep>();

        private sealed class AutomaticProcessingStep
        {
            public AutomaticProcessingStep(
                Button button,
                Func<string, string> processingAction)
            {
                Button = button;
                ProcessingAction = processingAction;
            }

            public Button Button { get; private set; }

            public Func<string, string> ProcessingAction { get; private set; }
        }

        private sealed class ReplacementRule
        {
            public ReplacementRule(string findText, string replacementText)
            {
                FindText = findText;
                ReplacementText = replacementText ?? string.Empty;
            }

            public string FindText { get; private set; }

            public string ReplacementText { get; private set; }
        }

        private sealed class ClipboardHistoryEntry
        {
            public ClipboardHistoryEntry(int number, string text)
            {
                Number = number;
                Text = text ?? string.Empty;
                CreatedAt = DateTime.Now;
            }

            public int Number { get; private set; }

            public string Text { get; set; }

            public DateTime CreatedAt { get; private set; }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AddClipboardFormatListener(IntPtr windowHandle);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveClipboardFormatListener(IntPtr windowHandle);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(
            IntPtr windowHandle,
            int id,
            uint modifiers,
            uint virtualKey);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(
            IntPtr windowHandle,
            int id);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(
            IntPtr windowHandle,
            int message,
            IntPtr wParam,
            IntPtr lParam);

        private const string ChineseListNumberPattern =
            "二十四|二十三|二十二|二十一|二十|十九|十八|十七|" +
            "十六|十五|十四|十三|十二|十一|十|九|八|七|六|五|四|三|二|一";

        private static readonly Regex CommonListPrefixRegex = new Regex(
            @"^[ \t]*(?:(?:" +
            @"[（(]\d{1,3}[）)][、.]?|" +
            @"<\d{1,3}>、?|" +
            @"\d{1,3}(?:\)\.|）\.|\)、|）、|[、）)>]|\.(?!\d))|" +
            @"(?:" + ChineseListNumberPattern + @")、|" +
            @"[（(](?:" + ChineseListNumberPattern + @")[）)]、?" +
            @")[ \t]*)+",
            RegexOptions.Compiled | RegexOptions.Multiline);

        public Form1()
        {
            InitializeComponent();
            InitializeOcrControls();
            RegisterWindowDragHandlers(this);
        }

        private void Form1_Load(object sender, EventArgs e)
        {
            initializingPreferences = true;
            try
            {
                LoadLanguagePreference();
                LoadModePreference();
                LoadClipboardWatchPreference();
            }
            finally
            {
                initializingPreferences = false;
            }

            ApplyLanguage();
            UpdateClipboardWatchControlsForProcessingMode();
            InitializeClipboardHistory();
            EnsureClipboardListenerAvailable();
            TryLoadClipboard(
                showSuccessMessage: false,
                clearEditorWhenNoText: liveClipboardRadioButton.Checked);
            EnsureClipboardHistoryEntry();
            UpdateTextStatistics();
            ApplyScreenSizeLimits();
            ReportCopyAllHotKeyRegistrationProblems();
        }

        private void ApplyScreenSizeLimits()
        {
            // 先完成一次布局，才能准确算出标题栏、工具栏等非编辑区所占的高度。
            this.PerformLayout();
            rootLayout.PerformLayout();

            Rectangle workingArea = Screen.FromControl(this).WorkingArea;
            int maximumWindowWidth = Math.Max(1, workingArea.Width);
            int maximumWindowHeight = Math.Max(1, workingArea.Height);
            int minimumWindowWidth = Math.Min(
                PreferredMinimumWindowWidth,
                maximumWindowWidth);
            int minimumWindowHeight = Math.Min(
                PreferredMinimumWindowHeight,
                maximumWindowHeight);

            // 文本框不单独限制高度，由 rootLayout 的百分比行占满
            // Processing Mode 上方的全部剩余空间；窗体本身负责屏幕限制。
            this.MinimumSize = new Size(
                minimumWindowWidth,
                minimumWindowHeight);
            this.MaximumSize = new Size(
                maximumWindowWidth,
                maximumWindowHeight);
            this.MaximizedBounds = workingArea;

            if (this.WindowState == FormWindowState.Normal)
            {
                if (this.Width > maximumWindowWidth)
                {
                    this.Width = maximumWindowWidth;
                }

                if (this.Height > maximumWindowHeight)
                {
                    this.Height = maximumWindowHeight;
                }
            }
        }

        private void Button1_Click(object sender, EventArgs e)
        {
            TryLoadClipboard(showSuccessMessage: true);
        }

        private void TextBox1_TextChanged(object sender, EventArgs e)
        {
            if (normalizingEditorLineEndings)
            {
                return;
            }

            NormalizeEditorLineEndingsIfNeeded();
            UpdateTextStatistics();
            UpdateSelectedHistoryEntry();
        }

        private void Button2_Click(object sender, EventArgs e)
        {
            TryCopyToClipboard(
                textBox1.Text,
                Localize(
                    "文本已复制，可去别的地方直接粘贴了",
                    "Text copied to the clipboard"));
        }

        private void Label1_Click(object sender, EventArgs e)
        {
            textBox1.Focus();
        }

        private void HistoryTabControl_SelectedIndexChanged(
            object sender,
            EventArgs e)
        {
            if (changingHistorySelection ||
                historyTabControl.SelectedTab == null)
            {
                return;
            }

            ClipboardHistoryEntry entry =
                historyTabControl.SelectedTab.Tag as ClipboardHistoryEntry;
            if (entry == null)
            {
                return;
            }

            changingHistorySelection = true;
            try
            {
                SetEditorText(
                    entry.Text,
                    preserveSelection: false,
                    synchronizeClipboard: false);
            }
            finally
            {
                changingHistorySelection = false;
            }

            textBox1.Focus();
        }

        private void HistoryTabControl_Selecting(
            object sender,
            TabControlCancelEventArgs e)
        {
            if (changingHistorySelection ||
                Control.MouseButtons != MouseButtons.Left ||
                e.TabPageIndex < 0)
            {
                return;
            }

            Point mousePosition = historyTabControl.PointToClient(
                Cursor.Position);
            Rectangle closeBounds = GetHistoryTabCloseRectangle(
                historyTabControl.GetTabRect(e.TabPageIndex));

            // 点击关闭区时不切换标签，关闭和切换始终使用两个独立区域。
            if (!closeBounds.IsEmpty && closeBounds.Contains(mousePosition))
            {
                e.Cancel = true;
            }
        }

        private void HistoryTabControl_DrawItem(
            object sender,
            DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= historyTabControl.TabPages.Count)
            {
                return;
            }

            TabPage page = historyTabControl.TabPages[e.Index];
            Rectangle tabBounds = e.Bounds;
            bool selected =
                (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            Color backgroundColor = selected
                ? SystemColors.Window
                : SystemColors.Control;

            using (SolidBrush backgroundBrush =
                new SolidBrush(backgroundColor))
            {
                e.Graphics.FillRectangle(backgroundBrush, tabBounds);
            }

            using (Pen borderPen = new Pen(
                selected
                    ? SystemColors.Highlight
                    : SystemColors.ControlDark))
            {
                e.Graphics.DrawRectangle(
                    borderPen,
                    tabBounds.X,
                    tabBounds.Y,
                    Math.Max(0, tabBounds.Width - 1),
                    Math.Max(0, tabBounds.Height - 1));
            }

            Rectangle closeBounds = GetHistoryTabCloseRectangle(tabBounds);
            int textRight = closeBounds.IsEmpty
                ? tabBounds.Right - 10
                : closeBounds.Left - 8;
            Rectangle textBounds = new Rectangle(
                tabBounds.Left + 10,
                tabBounds.Top + 1,
                Math.Max(0, textRight - tabBounds.Left - 10),
                Math.Max(0, tabBounds.Height - 2));

            TextRenderer.DrawText(
                e.Graphics,
                page.Text,
                historyTabControl.Font,
                textBounds,
                SystemColors.ControlText,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            if (!closeBounds.IsEmpty)
            {
                DrawHistoryTabCloseButton(e.Graphics, page, closeBounds);
            }
        }

        private void HistoryTabControl_MouseDown(
            object sender,
            MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            TabPage page = GetHistoryTabFromClosePoint(e.Location);
            if (!ReferenceEquals(pressedHistoryCloseTab, page))
            {
                InvalidateHistoryTab(pressedHistoryCloseTab);
                pressedHistoryCloseTab = page;
                InvalidateHistoryTab(pressedHistoryCloseTab);
            }
        }

        private void HistoryTabControl_MouseUp(
            object sender,
            MouseEventArgs e)
        {
            TabPage pressedPage = pressedHistoryCloseTab;
            pressedHistoryCloseTab = null;
            InvalidateHistoryTab(pressedPage);

            if (e.Button != MouseButtons.Left || pressedPage == null)
            {
                return;
            }

            // 必须在同一个标签的关闭区内按下并松开，才真正删除。
            if (ReferenceEquals(
                pressedPage,
                GetHistoryTabFromClosePoint(e.Location)))
            {
                DeleteHistoryTab(pressedPage);
            }
        }

        private void HistoryTabControl_MouseMove(
            object sender,
            MouseEventArgs e)
        {
            TabPage page = GetHistoryTabFromClosePoint(e.Location);
            if (ReferenceEquals(hoveredHistoryCloseTab, page))
            {
                return;
            }

            TabPage previousPage = hoveredHistoryCloseTab;
            hoveredHistoryCloseTab = page;
            InvalidateHistoryTab(previousPage);
            InvalidateHistoryTab(hoveredHistoryCloseTab);
        }

        private void HistoryTabControl_MouseLeave(
            object sender,
            EventArgs e)
        {
            TabPage previousPage = hoveredHistoryCloseTab;
            TabPage previouslyPressedPage = pressedHistoryCloseTab;
            hoveredHistoryCloseTab = null;
            pressedHistoryCloseTab = null;
            InvalidateHistoryTab(previousPage);
            if (!ReferenceEquals(previousPage, previouslyPressedPage))
            {
                InvalidateHistoryTab(previouslyPressedPage);
            }
        }

        private void InitializeClipboardHistory()
        {
            changingHistorySelection = true;
            try
            {
                historyTabControl.TabPages.Clear();
                nextClipboardHistoryNumber = 0;
                lastClipboardHistoryText = null;
                hoveredHistoryCloseTab = null;
                pressedHistoryCloseTab = null;
            }
            finally
            {
                changingHistorySelection = false;
            }
        }

        private void EnsureClipboardHistoryEntry()
        {
            if (historyTabControl.TabPages.Count == 0)
            {
                AddClipboardHistoryEntry(textBox1.Text);
            }
        }

        private bool LoadClipboardTextIntoHistory(
            string clipboardText,
            bool forceDisplay)
        {
            string newText = NormalizeLineEndings(clipboardText);

            if (string.Equals(
                lastClipboardHistoryText,
                newText,
                StringComparison.Ordinal))
            {
                if (forceDisplay &&
                    !string.Equals(textBox1.Text, newText, StringComparison.Ordinal))
                {
                    if (!SelectMostRecentHistoryEntry(newText))
                    {
                        AddClipboardHistoryEntry(newText);
                    }

                    return true;
                }

                return false;
            }

            lastClipboardHistoryText = newText;

            // 程序自身刚把相同内容写入剪贴板时，不重复创建标签。
            if (historyTabControl.TabPages.Count > 0 &&
                string.Equals(textBox1.Text, newText, StringComparison.Ordinal))
            {
                return false;
            }

            AddClipboardHistoryEntry(newText);
            return true;
        }

        private bool SelectMostRecentHistoryEntry(string text)
        {
            for (int index = historyTabControl.TabPages.Count - 1;
                index >= 0;
                index--)
            {
                TabPage page = historyTabControl.TabPages[index];
                ClipboardHistoryEntry entry =
                    page.Tag as ClipboardHistoryEntry;
                if (entry == null ||
                    !string.Equals(entry.Text, text, StringComparison.Ordinal))
                {
                    continue;
                }

                changingHistorySelection = true;
                try
                {
                    historyTabControl.SelectedTab = page;
                    SetEditorText(
                        entry.Text,
                        preserveSelection: false,
                        synchronizeClipboard: false);
                }
                finally
                {
                    changingHistorySelection = false;
                }

                return true;
            }

            return false;
        }

        private void AddClipboardHistoryEntry(string text)
        {
            ClipboardHistoryEntry entry = new ClipboardHistoryEntry(
                ++nextClipboardHistoryNumber,
                text);
            TabPage page = new TabPage();
            page.Name = "clipboardHistoryTab" + entry.Number;
            page.Tag = entry;
            UpdateHistoryTabPresentation(page, entry);

            changingHistorySelection = true;
            try
            {
                historyTabControl.TabPages.Add(page);
                historyTabControl.SelectedTab = page;
                SetEditorText(
                    entry.Text,
                    preserveSelection: false,
                    synchronizeClipboard: false);

                while (historyTabControl.TabPages.Count >
                    MaxClipboardHistoryEntries)
                {
                    TabPage oldestPage = historyTabControl.TabPages[0];
                    if (ReferenceEquals(hoveredHistoryCloseTab, oldestPage))
                    {
                        hoveredHistoryCloseTab = null;
                    }

                    if (ReferenceEquals(pressedHistoryCloseTab, oldestPage))
                    {
                        pressedHistoryCloseTab = null;
                    }

                    historyTabControl.TabPages.RemoveAt(0);
                    oldestPage.Dispose();
                }
            }
            finally
            {
                changingHistorySelection = false;
            }
        }

        private void UpdateSelectedHistoryEntry()
        {
            if (changingHistorySelection ||
                historyTabControl == null ||
                historyTabControl.SelectedTab == null)
            {
                return;
            }

            ClipboardHistoryEntry entry =
                historyTabControl.SelectedTab.Tag as ClipboardHistoryEntry;
            if (entry == null)
            {
                return;
            }

            entry.Text = textBox1.Text;
            UpdateHistoryTabPresentation(
                historyTabControl.SelectedTab,
                entry);
        }

        private void RefreshHistoryTabTitles()
        {
            if (historyTabControl == null)
            {
                return;
            }

            foreach (TabPage page in historyTabControl.TabPages)
            {
                ClipboardHistoryEntry entry =
                    page.Tag as ClipboardHistoryEntry;
                if (entry != null)
                {
                    UpdateHistoryTabPresentation(page, entry);
                }
            }
        }

        private void UpdateHistoryTabPresentation(
            TabPage page,
            ClipboardHistoryEntry entry)
        {
            string preview = Regex.Replace(
                entry.Text ?? string.Empty,
                @"\s+",
                " ").Trim();
            if (preview.Length == 0)
            {
                preview = Localize("（空）", "(empty)");
            }
            else if (preview.Length > ClipboardHistoryPreviewLength)
            {
                preview = preview.Substring(0, ClipboardHistoryPreviewLength) + "…";
            }

            page.Text = entry.Number.ToString() + " · " +
                entry.CreatedAt.ToString("HH:mm:ss") + " · " + preview;
            page.ToolTipText = Localize("字符数：", "Characters: ") +
                entry.Text.Length.ToString("N0") +
                Localize("；点击右侧 × 删除", "; click the × on the right to delete");
            InvalidateHistoryTab(page);
        }

        private Rectangle GetHistoryTabCloseRectangle(Rectangle tabBounds)
        {
            if (tabBounds.Width < ClipboardHistoryCloseSize + 40 ||
                tabBounds.Height <= 0)
            {
                return Rectangle.Empty;
            }

            int closeSize = Math.Min(
                ClipboardHistoryCloseSize,
                Math.Max(0, tabBounds.Height - 8));
            if (closeSize <= 0)
            {
                return Rectangle.Empty;
            }

            return new Rectangle(
                tabBounds.Right - closeSize - 8,
                tabBounds.Top + (tabBounds.Height - closeSize) / 2,
                closeSize,
                closeSize);
        }

        private TabPage GetHistoryTabFromClosePoint(Point location)
        {
            for (int index = 0;
                index < historyTabControl.TabPages.Count;
                index++)
            {
                Rectangle closeBounds = GetHistoryTabCloseRectangle(
                    historyTabControl.GetTabRect(index));
                if (!closeBounds.IsEmpty && closeBounds.Contains(location))
                {
                    return historyTabControl.TabPages[index];
                }
            }

            return null;
        }

        private void DrawHistoryTabCloseButton(
            Graphics graphics,
            TabPage page,
            Rectangle closeBounds)
        {
            bool pressed = ReferenceEquals(pressedHistoryCloseTab, page);
            bool hovered = ReferenceEquals(hoveredHistoryCloseTab, page);

            if (pressed || hovered)
            {
                Color closeBackground = pressed
                    ? Color.FromArgb(190, 45, 45)
                    : Color.FromArgb(222, 70, 65);
                using (SolidBrush closeBrush =
                    new SolidBrush(closeBackground))
                {
                    graphics.FillRectangle(closeBrush, closeBounds);
                }
            }

            Color glyphColor = pressed || hovered
                ? Color.White
                : SystemColors.ControlText;
            using (Pen glyphPen = new Pen(glyphColor, 1.8F))
            {
                int inset = 5;
                graphics.DrawLine(
                    glyphPen,
                    closeBounds.Left + inset,
                    closeBounds.Top + inset,
                    closeBounds.Right - inset - 1,
                    closeBounds.Bottom - inset - 1);
                graphics.DrawLine(
                    glyphPen,
                    closeBounds.Right - inset - 1,
                    closeBounds.Top + inset,
                    closeBounds.Left + inset,
                    closeBounds.Bottom - inset - 1);
            }
        }

        private void InvalidateHistoryTab(TabPage page)
        {
            if (page == null || historyTabControl == null)
            {
                return;
            }

            int index = historyTabControl.TabPages.IndexOf(page);
            if (index >= 0)
            {
                historyTabControl.Invalidate(
                    historyTabControl.GetTabRect(index));
            }
        }

        private void DeleteHistoryTab(TabPage page)
        {
            int removedIndex = historyTabControl.TabPages.IndexOf(page);
            if (removedIndex < 0)
            {
                return;
            }

            bool deletingSelectedTab = ReferenceEquals(
                historyTabControl.SelectedTab,
                page);
            changingHistorySelection = true;
            try
            {
                if (ReferenceEquals(hoveredHistoryCloseTab, page))
                {
                    hoveredHistoryCloseTab = null;
                }

                if (ReferenceEquals(pressedHistoryCloseTab, page))
                {
                    pressedHistoryCloseTab = null;
                }

                historyTabControl.TabPages.Remove(page);
                page.Dispose();

                if (deletingSelectedTab &&
                    historyTabControl.TabPages.Count > 0)
                {
                    int nextIndex = Math.Min(
                        removedIndex,
                        historyTabControl.TabPages.Count - 1);
                    historyTabControl.SelectedIndex = nextIndex;

                    ClipboardHistoryEntry nextEntry =
                        historyTabControl.SelectedTab.Tag as
                            ClipboardHistoryEntry;
                    if (nextEntry != null)
                    {
                        SetEditorText(
                            nextEntry.Text,
                            preserveSelection: false,
                            synchronizeClipboard: false);
                    }
                }
            }
            finally
            {
                changingHistorySelection = false;
            }

            if (historyTabControl.TabPages.Count == 0)
            {
                AddClipboardHistoryEntry(string.Empty);
            }

            textBox1.Focus();
        }

        // 兼容 Visual Studio 设计器偶尔自动生成的 Paint 事件绑定。
        private void rootLayout_Paint(object sender, PaintEventArgs e)
        {
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            try
            {
                clipboardListenerRegistered =
                    AddClipboardFormatListener(this.Handle);
            }
            catch (Exception)
            {
                clipboardListenerRegistered = false;
            }

            RegisterCopyAllHotKeys();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (clipboardUpdateTimer != null)
            {
                try
                {
                    clipboardUpdateTimer.Stop();
                }
                catch (ObjectDisposedException)
                {
                    // Designer 会在窗体句柄销毁前释放组件。
                }
            }

            if (clipboardListenerRegistered)
            {
                try
                {
                    RemoveClipboardFormatListener(this.Handle);
                }
                catch (Exception)
                {
                    // 窗口即将销毁，移除监听失败时无需阻止程序退出。
                }

                clipboardListenerRegistered = false;
            }

            UnregisterCopyAllHotKeys();

            base.OnHandleDestroyed(e);
        }

        private void RegisterCopyAllHotKeys()
        {
            copyAllHotKeyPrimaryRegistered = TryRegisterHotKey(
                CopyAllHotKeyPrimaryId,
                CopyAllHotKeyPrimaryModifiers,
                CopyAllHotKeyPrimaryKey);
            copyAllHotKeySecondaryRegistered = TryRegisterHotKey(
                CopyAllHotKeySecondaryId,
                CopyAllHotKeySecondaryModifiers,
                CopyAllHotKeySecondaryKey);
        }

        private bool TryRegisterHotKey(int id, uint modifiers, Keys key)
        {
            try
            {
                // 返回 false 通常表示该组合键已被其他程序注册。
                return RegisterHotKey(this.Handle, id, modifiers, (uint)key);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void UnregisterCopyAllHotKeys()
        {
            try
            {
                if (copyAllHotKeyPrimaryRegistered)
                {
                    UnregisterHotKey(this.Handle, CopyAllHotKeyPrimaryId);
                }

                if (copyAllHotKeySecondaryRegistered)
                {
                    UnregisterHotKey(this.Handle, CopyAllHotKeySecondaryId);
                }
            }
            catch (Exception)
            {
                // 窗口即将销毁，注销失败时无需阻止程序退出。
            }

            copyAllHotKeyPrimaryRegistered = false;
            copyAllHotKeySecondaryRegistered = false;
        }

        private void ReportCopyAllHotKeyRegistrationProblems()
        {
            if (copyAllHotKeyPrimaryRegistered &&
                copyAllHotKeySecondaryRegistered)
            {
                return;
            }

            if (!copyAllHotKeyPrimaryRegistered &&
                !copyAllHotKeySecondaryRegistered)
            {
                ShowStatus(
                    Localize(
                        "全局快捷键 " + CopyAllHotKeyPrimaryText + " 和 " +
                        CopyAllHotKeySecondaryText +
                        " 都被其他程序占用，请点击按钮复制",
                        "Hotkeys " + CopyAllHotKeyPrimaryText + " and " +
                        CopyAllHotKeySecondaryText +
                        " are both in use by other apps; use the button instead"));
            }
            else if (!copyAllHotKeyPrimaryRegistered)
            {
                ShowStatus(
                    Localize(
                        "全局快捷键 " + CopyAllHotKeyPrimaryText +
                        " 已被其他程序占用，请使用 " +
                        CopyAllHotKeySecondaryText,
                        "Hotkey " + CopyAllHotKeyPrimaryText +
                        " is in use by another app; use " +
                        CopyAllHotKeySecondaryText));
            }
            else
            {
                ShowStatus(
                    Localize(
                        "全局快捷键 " + CopyAllHotKeySecondaryText +
                        " 已被其他程序占用，请使用 " +
                        CopyAllHotKeyPrimaryText,
                        "Hotkey " + CopyAllHotKeySecondaryText +
                        " is in use by another app; use " +
                        CopyAllHotKeyPrimaryText));
            }
        }

        // 全局热键触发的“复制全部”。程序可能在后台或已最小化，
        // 因此不弹 MessageBox，也不抢焦点，只更新标题栏并播放提示音。
        private void CopyAllToClipboardByHotKey()
        {
            if (this.IsDisposed || this.Disposing)
            {
                return;
            }

            string text = textBox1.Text;
            if (string.IsNullOrEmpty(text))
            {
                ShowStatus(
                    Localize(
                        "文本框中没有可复制的内容",
                        "There is no text to copy"));
                PlayCopyAllHotKeySoundIfEnabled(false);
                return;
            }

            try
            {
                ExecuteClipboardOperation(
                    () => Clipboard.SetDataObject(text, true));
                RecordProgrammaticClipboardSequence();

                ShowStatus(
                    Localize(
                        "已通过快捷键复制全部内容，可去别的地方直接粘贴了",
                        "All text copied by hotkey"));
                PlayCopyAllHotKeySoundIfEnabled(true);
            }
            catch (ExternalException)
            {
                ShowStatus(
                    Localize(
                        "剪贴板正被其他程序占用，请稍后再试",
                        "The clipboard is in use by another application. Try again shortly"));
                PlayCopyAllHotKeySoundIfEnabled(false);
            }
            catch (ThreadStateException)
            {
                ShowStatus(
                    Localize(
                        "当前线程无法访问剪贴板",
                        "This thread cannot access the clipboard"));
                PlayCopyAllHotKeySoundIfEnabled(false);
            }
        }

        private static void PlayCopyAllHotKeySoundIfEnabled(bool success)
        {
            if (!PlayCopyAllHotKeySound)
            {
                return;
            }

            if (success)
            {
                System.Media.SystemSounds.Asterisk.Play();
            }
            else
            {
                System.Media.SystemSounds.Beep.Play();
            }
        }
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);

            if (m.Msg == WmHotKey)
            {
                int hotKeyId = m.WParam.ToInt32();
                if (hotKeyId == CopyAllHotKeyPrimaryId ||
                    hotKeyId == CopyAllHotKeySecondaryId)
                {
                    CopyAllToClipboardByHotKey();
                }

                return;
            }

            if (m.Msg == WmClipboardUpdate &&
                !this.Disposing &&
                !this.IsDisposed &&
                liveClipboardRadioButton != null &&
                clipboardUpdateTimer != null &&
                liveClipboardRadioButton.Checked &&
                !initializingPreferences)
            {
                // Clipboard.SetDataObject/Clipboard.Clear 也会触发 WM_CLIPBOARDUPDATE。
                // 用系统剪贴板序号准确忽略程序自己的写入，防止自动处理递归执行。
                uint currentSequenceNumber = GetClipboardSequenceNumber();
                if (currentSequenceNumber != 0 &&
                    currentSequenceNumber == programmaticClipboardSequenceNumber)
                {
                    return;
                }

                clipboardUpdateTimer.Stop();
                clipboardUpdateTimer.Start();
            }
        }

        private void RegisterWindowDragHandlers(Control parent)
        {
            // 只把非交互控件注册为拖动区域，保证编辑、点击和标签切换
            // 始终使用控件本身的标准鼠标行为。
            if (!IsInteractiveControl(parent))
            {
                parent.MouseDown += WindowDrag_MouseDown;
            }

            foreach (Control child in parent.Controls)
            {
                RegisterWindowDragHandlers(child);
            }
        }

        private void WindowDrag_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            Control sourceControl = sender as Control;
            if (IsInteractiveControl(sourceControl))
            {
                return;
            }

            ReleaseCapture();
            SendMessage(
                this.Handle,
                WmNcLeftButtonDown,
                new IntPtr(HtCaption),
                IntPtr.Zero);
        }

        private static bool IsInteractiveControl(Control control)
        {
            return control is TextBoxBase ||
                   control is ButtonBase ||
                   control is TabControl ||
                   control is ScrollBar ||
                   control is ComboBox ||
                   control is ListControl ||
                   control is NumericUpDown;
        }

        private void Timer1_Tick(object sender, EventArgs e)
        {
            this.Text = GetIdleWindowTitle();
            timer1.Stop();
        }

        private void ClipboardUpdateTimer_Tick(object sender, EventArgs e)
        {
            clipboardUpdateTimer.Stop();
            if (!liveClipboardRadioButton.Checked)
            {
                return;
            }

            uint sequence = GetClipboardSequenceNumber();
            if (sequence != 0 && sequence == programmaticClipboardSequenceNumber) return;
            if (TryStartClipboardOcr(false, true)) return;

            if (automaticProcessingModeRadioButton.Checked &&
                lockedAutomaticProcessingSteps.Count > 0)
            {
                TryAutomaticallyProcessClipboardChange();
                return;
            }

            TryLoadClipboard(
                showSuccessMessage: false,
                clearEditorWhenNoText: true,
                showErrorMessages: false,
                focusEditor: false);
        }

        private void Button3_Click(object sender, EventArgs e)
        {
            this.WindowState = FormWindowState.Minimized;
        }

        private void Button4_Click_1(object sender, EventArgs e)
        {
            if (textBox1.SelectionLength == 0)
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "请先在文本框中选择要复制的内容。",
                        "Select the text you want to copy first."),
                    Localize("未选择文本", "No text selected"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                textBox1.Focus();
                return;
            }

            TryCopyToClipboard(
                textBox1.SelectedText,
                Localize(
                    "已复制选中的内容，可去别的地方直接粘贴了",
                    "Selected text copied to the clipboard"));
        }

        private void Button5_Click(object sender, EventArgs e)
        {
            try
            {
                ExecuteClipboardOperation(Clipboard.Clear);
                RecordProgrammaticClipboardSequence();
                ShowStatus(Localize("剪贴板已清空", "Clipboard cleared"));
                textBox1.Focus();
            }
            catch (ExternalException)
            {
                ShowClipboardUnavailableMessage();
            }
            catch (ThreadStateException)
            {
                ShowStaThreadMessage();
            }
        }

        private void Button6_Click(object sender, EventArgs e)
        {
            if (automaticProcessingModeRadioButton.Checked &&
                IsAutomaticProcessingButtonLocked(button6))
            {
                ToggleAutomaticProcessingAction(button6, null);
                return;
            }

            ReplacementRule[] rules;
            if (!TryGetReplacementRules(out rules))
            {
                return;
            }

            if (automaticProcessingModeRadioButton.Checked)
            {
                // 锁定当前配置，之后修改输入框不会悄悄改变已锁定的操作。
                ReplacementRule[] lockedRules = rules;
                ToggleAutomaticProcessingAction(
                    button6,
                    value => ReplaceAllByRules(value, lockedRules));
                return;
            }

            int replacementCount;
            string replacedText = ReplaceAllByRules(
                textBox1.Text,
                rules,
                out replacementCount);
            if (replacementCount == 0)
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "要替换的内容在文本框中不存在。",
                        "The text to find does not exist in the editor."),
                    Localize("未找到内容", "Text not found"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                textBox1.Focus();
                return;
            }

            SetEditorText(replacedText);
            ShowStatus(
                Localize("已替换 ", "Replaced ") + replacementCount +
                Localize(" 处内容", " occurrence(s)"));
            textBox1.Focus();
        }

        private void ButtonReplaceCurrent_Click(object sender, EventArgs e)
        {
            ReplacementRule[] rules;
            if (!TryGetReplacementRules(out rules))
            {
                return;
            }

            int matchedRuleIndex = FindRuleForSelectedText(rules);
            if (matchedRuleIndex < 0 &&
                !TrySelectNextOccurrence(
                    rules.Select(rule => rule.FindText).ToArray(),
                    out matchedRuleIndex))
            {
                return;
            }

            ReplacementRule matchedRule = rules[matchedRuleIndex];
            if (string.Equals(
                textBox1.SelectedText,
                matchedRule.ReplacementText,
                StringComparison.Ordinal))
            {
                ShowReplacementTextUnchangedMessage();
                return;
            }

            int matchStart = textBox1.SelectionStart;
            string replacedText = textBox1.Text
                .Remove(matchStart, matchedRule.FindText.Length)
                .Insert(matchStart, matchedRule.ReplacementText);

            SetEditorText(replacedText, preserveSelection: false);
            textBox1.Focus();
            textBox1.Select(
                matchStart,
                matchedRule.ReplacementText.Length);
            textBox1.ScrollToCaret();
            ShowStatus(Localize("已替换当前匹配项", "Current match replaced"));
        }

        private bool TryGetFindTerms(out string[] findTerms)
        {
            string rawFindText = textBox2.Text;
            if (string.IsNullOrEmpty(rawFindText))
            {
                findTerms = null;
                MessageBox.Show(
                    this,
                    Localize(
                        "要查找的内容不能为空。",
                        "The text to find cannot be empty."),
                    Localize("无法查找", "Cannot find"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                textBox2.Focus();
                return false;
            }

            findTerms = rawFindText.Split(
                new[] { MultiValueSeparator },
                StringSplitOptions.None);
            if (findTerms.Any(string.IsNullOrEmpty))
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "查找内容中的 &&& 两侧都必须有文字，不能包含空的查找项。",
                        "Each &&& separator in Find must have text on both sides; empty find items are not allowed."),
                    Localize("查找格式无效", "Invalid find format"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                textBox2.Focus();
                return false;
            }

            return true;
        }

        private bool TryGetReplacementRules(out ReplacementRule[] rules)
        {
            rules = null;
            string[] findTerms;
            if (!TryGetFindTerms(out findTerms))
            {
                return false;
            }

            string rawReplacementText = textBox3.Text ?? string.Empty;
            string[] replacementTerms;
            if (rawReplacementText.Length == 0)
            {
                replacementTerms = Enumerable.Repeat(
                    string.Empty,
                    findTerms.Length).ToArray();
            }
            else
            {
                replacementTerms = rawReplacementText.Split(
                    new[] { MultiValueSeparator },
                    StringSplitOptions.None);
            }

            if (replacementTerms.Length != findTerms.Length)
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "查找项和替换项的数量必须相同。请使用 &&& 分隔一一对应的内容。",
                        "Find and replacement item counts must match. Use &&& to separate corresponding items."),
                    Localize("替换格式无效", "Invalid replacement format"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                textBox3.Focus();
                return false;
            }

            rules = findTerms
                .Select((findText, index) =>
                    new ReplacementRule(
                        findText,
                        replacementTerms[index]))
                .Where(rule => !string.Equals(
                    rule.FindText,
                    rule.ReplacementText,
                    StringComparison.Ordinal))
                .ToArray();

            if (rules.Length == 0)
            {
                ShowReplacementTextUnchangedMessage();
                return false;
            }

            return true;
        }

        private void ShowReplacementTextUnchangedMessage()
        {
            MessageBox.Show(
                this,
                Localize(
                    "替换前后的内容相同，文本未发生变化。",
                    "The find and replacement text are identical."),
                Localize("文本未变化", "Text unchanged"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            textBox1.Focus();
        }

        private void ButtonFindNext_Click(object sender, EventArgs e)
        {
            FindNextOccurrence();
        }

        private void TextBox2_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.SuppressKeyPress = true;
            FindNextOccurrence();
        }

        private void FindNextOccurrence()
        {
            TrySelectNextOccurrence();
        }

        private bool TrySelectNextOccurrence()
        {
            string[] searchTerms;
            if (!TryGetFindTerms(out searchTerms))
            {
                return false;
            }

            int matchedTermIndex;
            return TrySelectNextOccurrence(
                searchTerms,
                out matchedTermIndex);
        }

        private bool TrySelectNextOccurrence(
            string[] searchTerms,
            out int matchedTermIndex)
        {
            matchedTermIndex = -1;

            string editorText = textBox1.Text;
            int startIndex = Math.Min(
                textBox1.SelectionStart + textBox1.SelectionLength,
                editorText.Length);
            int matchIndex;
            bool found = TryFindEarliestMatch(
                editorText,
                startIndex,
                searchTerms,
                StringComparison.CurrentCultureIgnoreCase,
                out matchIndex,
                out matchedTermIndex);
            bool wrappedToStart = false;

            if (!found && startIndex > 0)
            {
                found = TryFindEarliestMatch(
                    editorText,
                    0,
                    searchTerms,
                    StringComparison.CurrentCultureIgnoreCase,
                    out matchIndex,
                    out matchedTermIndex);
                wrappedToStart = found;
            }

            if (!found)
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "没有找到与查找内容匹配的文本。",
                        "No matching text was found."),
                    Localize("查找完成", "Find complete"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                textBox2.Focus();
                return false;
            }

            textBox1.Focus();
            textBox1.Select(
                matchIndex,
                searchTerms[matchedTermIndex].Length);
            textBox1.ScrollToCaret();
            ShowStatus(
                wrappedToStart
                    ? Localize(
                        "已从开头继续查找并选中匹配项",
                        "Search wrapped to the beginning; match selected")
                    : Localize("已选中匹配项", "Match selected"));
            return true;
        }

        private int FindRuleForSelectedText(ReplacementRule[] rules)
        {
            if (textBox1.SelectionLength == 0)
            {
                return -1;
            }

            for (int index = 0; index < rules.Length; index++)
            {
                if (textBox1.SelectionLength == rules[index].FindText.Length &&
                    string.Equals(
                        textBox1.SelectedText,
                        rules[index].FindText,
                        StringComparison.CurrentCultureIgnoreCase))
                {
                    return index;
                }
            }

            return -1;
        }

        private void button7_Click(object sender, EventArgs e)
        {
            this.Close();
        }

        private void button8_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(
                button8,
                value => value.Replace(" ", ""));
        }

        private void button9_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(
                button9,
                value => CommonListPrefixRegex.Replace(value, string.Empty));
        }

        private void button10_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button10, value => value.ToUpper());
        }

        private void button11_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button11, value => value.ToLower());
        }

        private void button12_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(
                button12,
                value => value
                    .Replace(" ", "")
                    .Replace("\t", "")
                    .Replace("\n", "")
                    .Replace("\r", "")
                    .Trim());
        }

        private void button13_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button13, TransformRemoveLineNumbers);
        }

        private static string TransformRemoveLineNumbers(string value)
        {
            string[] lines = SplitLines(value);
            for (int i = 0; i < lines.Length; i++)
            {
                lines[i] = Regex.Replace(lines[i], @"^[ \t]*\d+[ \t]+", string.Empty)
                    .TrimStart();
            }

            return string.Join(Environment.NewLine, lines);
        }

        private void button14_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(
                button14,
                value => value.Replace("->", "").Replace(">>>", ""));
        }

        private void button15_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button15, TransformToTitleCase);
        }

        private static string TransformToTitleCase(string value)
        {
            System.Globalization.TextInfo textInfo =
                Thread.CurrentThread.CurrentCulture.TextInfo;
            return textInfo.ToTitleCase(value);
        }

        private void button16_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button16, value => string.Empty);
        }

        private void button17_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button17, TransformAddLineNumbers);
        }

        private static string TransformAddLineNumbers(string value)
        {
            string[] lines = SplitLines(value)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .ToArray();

            for (int i = 0; i < lines.Length; i++)
            {
                lines[i] = (i + 1) + ". " + lines[i];
            }

            return string.Join(Environment.NewLine, lines);
        }

        private void button18_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button18, TransformTrimLineStarts);
        }

        private static string TransformTrimLineStarts(string value)
        {
            string[] lines = SplitLines(value);
            for (int i = 0; i < lines.Length; i++)
            {
                lines[i] = lines[i].TrimStart();
            }

            return string.Join(Environment.NewLine, lines);
        }

        private void button19_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button19, TransformRemoveLeadingDashes);
        }

        private static string TransformRemoveLeadingDashes(string value)
        {
            string[] lines = SplitLines(value);

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimStart();
                if (line.StartsWith("-"))
                {
                    line = line.Substring(1).TrimStart();
                }

                lines[i] = line;
            }

            return string.Join(Environment.NewLine, lines);
        }

        private void button20_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(
                button20,
                value => string.Join(
                    Environment.NewLine,
                    SplitLines(value)
                        .Where(line => !string.IsNullOrWhiteSpace(line))
                        .ToArray()));
        }

        private void button21_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button21, RemoveNumberedTitles);
        }

        private static string RemoveNumberedTitles(string input)
        {
            string pattern = @"^[ \t]*\d+\.(?!\d)[ \t]*";
            string result = Regex.Replace(input, pattern, string.Empty, RegexOptions.Multiline);
            return result;
        }

        private void button22_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button22, RemoveLeadingDot);
        }

        public static string RemoveLeadingDot(string input)
        {
            // 匹配每行句首前的点号及其左右的空格
            string pattern = @"^[ \t]*\.[ \t]*";

            // 使用正则表达式替换匹配到的内容为空字符串
            string result = Regex.Replace(input, pattern, string.Empty, RegexOptions.Multiline);

            return result;
        }

        private void button23_Click(object sender, EventArgs e)
        {
            HandleTextProcessingButton(button23, TransformJoinParagraphLines);
        }

        private static string TransformJoinParagraphLines(string value)
        {
            string[] lines = SplitLines(value);
            List<string> outputLines = new List<string>();
            StringBuilder paragraph = new StringBuilder();

            foreach (string line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (paragraph.Length > 0)
                    {
                        paragraph.Append(' ');
                    }

                    paragraph.Append(line.TrimEnd());
                }
                else
                {
                    FlushParagraph(outputLines, paragraph);
                    outputLines.Add(string.Empty);
                }
            }

            FlushParagraph(outputLines, paragraph);
            return string.Join(Environment.NewLine, outputLines);
        }

        private void buttonIndent2_Click(object sender, EventArgs e)
        {
            AddLeadingSpaces(2);
        }

        private void buttonIndent4_Click(object sender, EventArgs e)
        {
            AddLeadingSpaces(4);
        }

        private void buttonIndent8_Click(object sender, EventArgs e)
        {
            AddLeadingSpaces(8);
        }

        private void buttonIndent12_Click(object sender, EventArgs e)
        {
            AddLeadingSpaces(12);
        }

        private void AddLeadingSpaces(int count)
        {
            Button button = count == 2
                ? buttonIndent2
                : count == 4
                    ? buttonIndent4
                    : count == 8
                        ? buttonIndent8
                        : buttonIndent12;
            HandleTextProcessingButton(
                button,
                value => TransformAddLeadingSpaces(value, count));
        }

        private static string TransformAddLeadingSpaces(string value, int count)
        {
            string prefix = new string(' ', count);
            string[] lines = SplitLines(value);
            for (int i = 0; i < lines.Length; i++)
            {
                // 空行保持为空，避免产生肉眼不可见但实际存在的尾随空格。
                if (lines[i].Length > 0)
                {
                    lines[i] = prefix + lines[i];
                }
            }

            return string.Join(Environment.NewLine, lines);
        }

        private void HandleTextProcessingButton(
            Button button,
            Func<string, string> processingAction)
        {
            if (automaticProcessingModeRadioButton.Checked)
            {
                ToggleAutomaticProcessingAction(button, processingAction);
                return;
            }

            SetEditorText(processingAction(textBox1.Text));
        }

        private void ToggleAutomaticProcessingAction(
            Button button,
            Func<string, string> processingAction)
        {
            if (button == null)
            {
                return;
            }

            AutomaticProcessingStep existingStep =
                FindAutomaticProcessingStep(button);
            string buttonName = GetAutomaticProcessingButtonName(button);

            if (existingStep != null)
            {
                lockedAutomaticProcessingSteps.Remove(existingStep);
                SetAutomaticProcessingButtonAppearance(button, false);
                RefreshLockedAutomaticProcessingButtons();
                ShowStatus(
                    Localize(
                        "已从自动处理步骤中解锁：",
                        "Removed from automatic steps: ") +
                    buttonName +
                    Localize(
                        "；剩余步骤数：",
                        "; remaining steps: ") +
                    lockedAutomaticProcessingSteps.Count);
                return;
            }

            if (processingAction == null)
            {
                return;
            }

            lockedAutomaticProcessingSteps.Add(
                new AutomaticProcessingStep(button, processingAction));
            RefreshLockedAutomaticProcessingButtons();
            ShowStatus(
                Localize("已锁定为自动处理第 ", "Locked as automatic step ") +
                lockedAutomaticProcessingSteps.Count +
                Localize(" 步：", ": ") +
                buttonName);
        }

        private AutomaticProcessingStep FindAutomaticProcessingStep(
            Button button)
        {
            return lockedAutomaticProcessingSteps.FirstOrDefault(
                step => ReferenceEquals(step.Button, button));
        }

        private bool IsAutomaticProcessingButtonLocked(Button button)
        {
            return FindAutomaticProcessingStep(button) != null;
        }

        private static string GetAutomaticProcessingButtonName(Button button)
        {
            if (button == null)
            {
                return string.Empty;
            }

            return button.Text.StartsWith("🔒 ", StringComparison.Ordinal)
                ? button.Text.Substring(3)
                : button.Text;
        }

        private void RefreshLockedAutomaticProcessingButtons()
        {
            SetToolTips();
            for (int index = 0;
                index < lockedAutomaticProcessingSteps.Count;
                index++)
            {
                AutomaticProcessingStep step =
                    lockedAutomaticProcessingSteps[index];
                SetAutomaticProcessingButtonAppearance(step.Button, true);
                toolTip1.SetToolTip(
                    step.Button,
                    Localize("自动处理第 ", "Automatic step ") +
                    (index + 1) +
                    Localize(
                        " 步；再次点击可解锁",
                        "; click again to unlock"));
            }
        }

        private void ClearAutomaticProcessingActions()
        {
            foreach (AutomaticProcessingStep step in
                lockedAutomaticProcessingSteps)
            {
                SetAutomaticProcessingButtonAppearance(step.Button, false);
            }

            lockedAutomaticProcessingSteps.Clear();
            SetToolTips();
        }

        private void SetAutomaticProcessingButtonAppearance(
            Button button,
            bool locked)
        {
            if (locked)
            {
                if (!button.Text.StartsWith("🔒 ", StringComparison.Ordinal))
                {
                    button.Text = "🔒 " + button.Text;
                }

                button.UseVisualStyleBackColor = false;
                button.FlatStyle = FlatStyle.Flat;
                button.BackColor = Color.FromArgb(218, 90, 55);
                button.ForeColor = Color.White;
                button.FlatAppearance.BorderColor = Color.FromArgb(151, 52, 28);
                button.FlatAppearance.BorderSize = 2;
                return;
            }

            if (button.Text.StartsWith("🔒 ", StringComparison.Ordinal))
            {
                button.Text = button.Text.Substring(3);
            }

            button.FlatStyle = FlatStyle.Standard;
            button.UseVisualStyleBackColor = true;
            button.BackColor = SystemColors.Control;
            button.ForeColor = SystemColors.ControlText;
        }

        private void buttonLanguage_Click(object sender, EventArgs e)
        {
            useEnglish = !useEnglish;
            ApplyLanguage();
            ApplyScreenSizeLimits();

            if (!SaveLanguagePreference())
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "界面语言已经切换，但无法保存设置。下次启动时可能恢复为默认语言。",
                        "The interface language changed, but the setting could not be saved."),
                    Localize("设置未保存", "Setting not saved"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private void ProcessingModeRadioButton_CheckedChanged(
            object sender,
            EventArgs e)
        {
            RadioButton selectedMode = sender as RadioButton;
            if (initializingPreferences ||
                selectedMode == null ||
                !selectedMode.Checked)
            {
                return;
            }

            if (automaticProcessingModeRadioButton.Checked)
            {
                if (!clipboardListenerRegistered)
                {
                    initializingPreferences = true;
                    try
                    {
                        automaticProcessingModeRadioButton.Checked = false;
                        regularModeRadioButton.Checked = true;
                    }
                    finally
                    {
                        initializingPreferences = false;
                    }

                    UpdateClipboardWatchControlsForProcessingMode();
                    SaveModePreference();
                    ShowClipboardListenerUnavailableMessage();
                    return;
                }

                initializingPreferences = true;
                try
                {
                    liveClipboardRadioButton.Checked = true;
                    startupClipboardRadioButton.Checked = false;
                }
                finally
                {
                    initializingPreferences = false;
                }

                SaveClipboardWatchPreference();
                TryLoadClipboard(
                    showSuccessMessage: false,
                    clearEditorWhenNoText: true,
                    showErrorMessages: false,
                    focusEditor: false);
            }
            else
            {
                ClearAutomaticProcessingActions();
            }

            UpdateClipboardWatchControlsForProcessingMode();

            if (!SaveModePreference())
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "处理模式已经切换，但无法保存设置。下次启动时可能恢复为常规模式。",
                        "The processing mode changed, but the setting could not be saved."),
                    Localize("设置未保存", "Setting not saved"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            ShowStatus(
                automaticProcessingModeRadioButton.Checked
                    ? Localize(
                        "已切换为自动处理模式；可按执行顺序锁定多个文本处理按钮和“全部替换”",
                        "Automatic processing selected; lock multiple actions in the order they should run")
                    : directClipboardModeRadioButton.Checked
                    ? Localize(
                        "已切换为直接修改剪贴板模式",
                        "Direct clipboard mode selected")
                    : Localize(
                        "已切换为常规模式",
                        "Normal mode selected"));
        }

        private void UpdateClipboardWatchControlsForProcessingMode()
        {
            bool monitoringIsForced = automaticProcessingModeRadioButton.Checked;
            startupClipboardRadioButton.Enabled = !monitoringIsForced;
            liveClipboardRadioButton.Enabled = !monitoringIsForced;
        }

        private void LiveClipboardRadioButton_CheckedChanged(
            object sender,
            EventArgs e)
        {
            if (initializingPreferences)
            {
                return;
            }

            if (liveClipboardRadioButton.Checked &&
                !clipboardListenerRegistered)
            {
                initializingPreferences = true;
                try
                {
                    startupClipboardRadioButton.Checked = true;
                }
                finally
                {
                    initializingPreferences = false;
                }

                clipboardUpdateTimer.Stop();
                SaveClipboardWatchPreference();
                ShowClipboardListenerUnavailableMessage();
                return;
            }

            if (!SaveClipboardWatchPreference())
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "剪贴板监听模式已经切换，但无法保存设置。下次启动时可能恢复为仅启动时导入。",
                        "The clipboard listening mode changed, but the setting could not be saved."),
                    Localize("设置未保存", "Setting not saved"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }

            if (liveClipboardRadioButton.Checked)
            {
                TryLoadClipboard(
                    showSuccessMessage: false,
                    clearEditorWhenNoText: true,
                    focusEditor: false);
            }
            else
            {
                clipboardUpdateTimer.Stop();
            }

            ShowStatus(
                liveClipboardRadioButton.Checked
                    ? Localize(
                        "已启用剪贴板实时监听",
                        "Live clipboard monitoring enabled")
                    : Localize(
                        "已切换为仅启动时导入剪贴板",
                        "Import clipboard at startup only"));
        }

        private void buttonDeveloperApps_Click(object sender, EventArgs e)
        {
            OpenWebsite(
                useEnglish
                    ? DeveloperStoreUrlEnglish
                    : DeveloperStoreUrlChinese);
        }

        private void buttonLatestVersion_Click(object sender, EventArgs e)
        {
            OpenWebsite(LatestVersionUrl);
        }

        private void OpenWebsite(string url)
        {
            try
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "无法打开默认浏览器。请检查系统的浏览器设置。",
                        "The default browser could not be opened. Check your browser settings.") +
                    Environment.NewLine + ex.Message,
                    Localize("无法打开网页", "Cannot open web page"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private bool TryLoadClipboard(
            bool showSuccessMessage,
            bool clearEditorWhenNoText = false,
            bool showErrorMessages = true,
            bool focusEditor = true)
        {
            try
            {
                if (TryStartClipboardOcr(showSuccessMessage, !focusEditor)) return true;
                string clipboardText = ExecuteClipboardOperation(
                    () => Clipboard.ContainsText()
                        ? Clipboard.GetText(TextDataFormat.UnicodeText)
                        : null);

                if (clipboardText == null)
                {
                    if (clearEditorWhenNoText)
                    {
                        LoadClipboardTextIntoHistory(
                            string.Empty,
                            forceDisplay: false);
                    }

                    if (showSuccessMessage)
                    {
                        MessageBox.Show(
                            this,
                            Localize(
                                "剪贴板中没有可读取的文本，原有内容未被更改。",
                                "The clipboard does not contain readable text. The editor was not changed."),
                            Localize("没有文本", "No text"),
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    }

                    return false;
                }

                LoadClipboardTextIntoHistory(
                    clipboardText,
                    forceDisplay: showSuccessMessage);
                if (showSuccessMessage)
                {
                    ShowStatus(
                        Localize(
                            "已将剪贴板内容载入文本框",
                            "Clipboard text loaded into the editor"));
                }

                if (focusEditor)
                {
                    textBox1.Focus();
                }

                return true;
            }
            catch (ExternalException)
            {
                if (showErrorMessages)
                {
                    ShowClipboardUnavailableMessage();
                }

                return false;
            }
            catch (ThreadStateException)
            {
                if (showErrorMessages)
                {
                    ShowStaThreadMessage();
                }

                return false;
            }
        }

        private void TryAutomaticallyProcessClipboardChange()
        {
            AutomaticProcessingStep[] processingSteps =
                lockedAutomaticProcessingSteps.ToArray();
            if (processingSteps.Length == 0)
            {
                return;
            }

            try
            {
                uint sourceSequenceNumber = GetClipboardSequenceNumber();
                if (sourceSequenceNumber != 0 &&
                    sourceSequenceNumber == programmaticClipboardSequenceNumber)
                {
                    return;
                }

                string clipboardText = ExecuteClipboardOperation(
                    () => Clipboard.ContainsText()
                        ? Clipboard.GetText(TextDataFormat.UnicodeText)
                        : null);

                if (clipboardText == null)
                {
                    LoadClipboardTextIntoHistory(
                        string.Empty,
                        forceDisplay: false);
                    return;
                }

                string sourceText = NormalizeLineEndings(clipboardText);
                string processedText = sourceText;
                foreach (AutomaticProcessingStep step in processingSteps)
                {
                    processedText = NormalizeLineEndings(
                        step.ProcessingAction(processedText));
                }

                LoadClipboardTextIntoHistory(
                    processedText,
                    forceDisplay: true);

                bool textChanged = !string.Equals(
                    sourceText,
                    processedText,
                    StringComparison.Ordinal);
                if (textChanged)
                {
                    ExecuteClipboardOperation(
                        () =>
                        {
                            if (processedText.Length == 0)
                            {
                                Clipboard.Clear();
                            }
                            else
                            {
                                Clipboard.SetDataObject(processedText, true);
                            }
                        });
                    RecordProgrammaticClipboardSequence();
                }

                ShowStatus(
                    (textChanged
                        ? Localize(
                            "已自动处理并写回剪贴板：",
                            "Automatically processed and copied: ")
                        : Localize(
                            "剪贴板内容无需更改：",
                            "No clipboard changes needed: ")) +
                    string.Join(
                        " → ",
                        processingSteps
                            .Select(step =>
                                GetAutomaticProcessingButtonName(step.Button))
                            .ToArray()));
            }
            catch (ExternalException)
            {
                // 实时监听期间不弹出窗口打断用户，下次剪贴板变化时会自动重试。
                ShowStatus(
                    Localize(
                        "自动处理失败：剪贴板暂时被占用",
                        "Automatic processing failed: clipboard is temporarily busy"));
            }
            catch (ThreadStateException)
            {
                ShowStatus(
                    Localize(
                        "自动处理失败：当前线程无法访问剪贴板",
                        "Automatic processing failed: this thread cannot access the clipboard"));
            }
        }

        private bool TryCopyToClipboard(string value, string successMessage)
        {
            if (string.IsNullOrEmpty(value))
            {
                MessageBox.Show(
                    this,
                    Localize(
                        "文本框中没有可复制的内容。",
                        "There is no text to copy."),
                    Localize("没有文本", "No text"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                textBox1.Focus();
                return false;
            }

            try
            {
                ExecuteClipboardOperation(() => Clipboard.SetDataObject(value, true));
                RecordProgrammaticClipboardSequence();

                ShowStatus(successMessage);
                textBox1.Focus();
                return true;
            }
            catch (ExternalException)
            {
                ShowClipboardUnavailableMessage();
                return false;
            }
            catch (ThreadStateException)
            {
                ShowStaThreadMessage();
                return false;
            }
        }

        private static T ExecuteClipboardOperation<T>(Func<T> operation)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return operation();
                }
                catch (ExternalException) when (attempt < ClipboardRetryCount)
                {
                    Thread.Sleep(ClipboardRetryDelayMilliseconds);
                }
            }
        }

        private static void ExecuteClipboardOperation(Action operation)
        {
            ExecuteClipboardOperation(
                () =>
                {
                    operation();
                    return true;
                });
        }

        private void ShowClipboardUnavailableMessage()
        {
            MessageBox.Show(
                this,
                Localize(
                    "剪贴板正被其他程序占用，请稍后再试。",
                    "The clipboard is in use by another application. Try again shortly."),
                Localize("剪贴板暂时不可用", "Clipboard unavailable"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            textBox1.Focus();
        }

        private void EnsureClipboardListenerAvailable()
        {
            if (!liveClipboardRadioButton.Checked ||
                clipboardListenerRegistered)
            {
                return;
            }

            initializingPreferences = true;
            try
            {
                startupClipboardRadioButton.Checked = true;
                if (automaticProcessingModeRadioButton.Checked)
                {
                    automaticProcessingModeRadioButton.Checked = false;
                    regularModeRadioButton.Checked = true;
                    ClearAutomaticProcessingActions();
                }
            }
            finally
            {
                initializingPreferences = false;
            }

            SaveClipboardWatchPreference();
            SaveModePreference();
            UpdateClipboardWatchControlsForProcessingMode();
            ShowClipboardListenerUnavailableMessage();
        }

        private void ShowClipboardListenerUnavailableMessage()
        {
            MessageBox.Show(
                this,
                Localize(
                    "系统无法注册剪贴板变化通知，程序已回退到“仅启动时导入”模式。",
                    "Windows clipboard change notifications are unavailable. The app has returned to startup-only mode."),
                Localize("无法启用实时监听", "Live monitoring unavailable"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        private void ShowStaThreadMessage()
        {
            MessageBox.Show(
                this,
                Localize(
                    "当前程序线程不支持剪贴板操作。请确认程序入口 Main 方法带有 [STAThread] 标记。",
                    "This application thread cannot access the clipboard. Ensure Main has the [STAThread] attribute."),
                Localize("无法访问剪贴板", "Cannot access clipboard"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        private void ShowStatus(string message)
        {
            this.Text = message;
            timer1.Stop();
            timer1.Interval = 2000;
            timer1.Start();
        }

        private void SetEditorText(
            string value,
            bool preserveSelection = true,
            bool synchronizeClipboard = true)
        {
            string newValue = NormalizeLineEndings(value);
            int selectionStart = preserveSelection ? textBox1.SelectionStart : 0;
            int selectionLength = preserveSelection ? textBox1.SelectionLength : 0;

            if (!string.Equals(textBox1.Text, newValue, StringComparison.Ordinal))
            {
                textBox1.Text = newValue;
            }

            selectionStart = Math.Min(selectionStart, textBox1.TextLength);
            selectionLength = Math.Min(
                selectionLength,
                textBox1.TextLength - selectionStart);
            textBox1.Select(selectionStart, selectionLength);

            if (synchronizeClipboard && directClipboardModeRadioButton.Checked)
            {
                TrySynchronizeClipboard(newValue);
            }
        }

        private void UpdateTextStatistics()
        {
            int lineCount = textBox1.TextLength == 0
                ? 0
                : SplitLines(textBox1.Text).Length;
            label1.Text = Localize("字符数：", "Characters: ") +
                textBox1.TextLength.ToString("N0") +
                Localize("    行数：", "    Lines: ") +
                lineCount.ToString("N0");
        }

        private bool TrySynchronizeClipboard(string value)
        {
            try
            {
                ExecuteClipboardOperation(
                    () =>
                    {
                        if (string.IsNullOrEmpty(value))
                        {
                            Clipboard.Clear();
                        }
                        else
                        {
                            Clipboard.SetDataObject(value, true);
                        }
                    });
                RecordProgrammaticClipboardSequence();

                ShowStatus(
                    string.IsNullOrEmpty(value)
                        ? Localize(
                            "处理完成，文本框和剪贴板均已清空",
                            "Processing complete; editor and clipboard cleared")
                        : Localize(
                            "处理完成，结果已同步到剪贴板",
                            "Processing complete; clipboard updated"));
                return true;
            }
            catch (ExternalException)
            {
                ShowClipboardUnavailableMessage();
                return false;
            }
            catch (ThreadStateException)
            {
                ShowStaThreadMessage();
                return false;
            }
        }

        private void RecordProgrammaticClipboardSequence()
        {
            programmaticClipboardSequenceNumber = GetClipboardSequenceNumber();
        }

        private string Localize(string chineseText, string englishText)
        {
            return useEnglish ? englishText : chineseText;
        }

        private string GetIdleWindowTitle()
        {
            return Localize(
                "ClipEditor - 剪贴板文本整理工具 - Alright Peaches Studio 荣誉出品",
                "ClipEditor - A Clipboard Text Toolkit - Made by Alright Peaches Studio");
        }

        private void ApplyLanguage()
        {
            UpdateOcrLanguage();
            timer1.Stop();
            this.Text = GetIdleWindowTitle();

            brandLabel.Text = "Made by Alright Peaches Studio";
            buttonLanguage.Text = useEnglish ? "简体中文" : "English";
            buttonLatestVersion.Text = Localize("最新版", "Latest version");
            buttonDeveloperApps.Text = Localize(
                "开发者其他软件和应用",
                "More apps");

            modeGroupBox.Text = Localize("处理模式", "Processing mode");
            regularModeRadioButton.Text = Localize(
                "常规模式（手动复制或点击下方按钮复制）",
                "Normal (manual copy or click button above to copy)");
            directClipboardModeRadioButton.Text = Localize(
                "直接修改剪贴板（处理后自动复制进剪切板）",
                "Direct clipboard (auto-copy after processing)");
            automaticProcessingModeRadioButton.Text = Localize(
                "自动处理（按锁定顺序执行多个操作）",
                "Automatic (run multiple locked actions in order)");

            clipboardWatchGroupBox.Text = Localize(
                "剪贴板监听模式",
                "Clipboard monitoring");
            startupClipboardRadioButton.Text = Localize(
                "仅在程序启动时导入剪贴板",
                "Import clipboard at startup only");
            liveClipboardRadioButton.Text = Localize(
                "实时监听（剪贴板变化时自动更新文本框）",
                "Live monitoring (update editor when clipboard changes)");

            button1.Text = Localize("从剪贴板粘贴", "Paste from clipboard");
            button2.Text = Localize("复制全部内容进剪切板", "Copy all to clipboard");
            button4.Text = Localize("复制选中内容进剪切板", "Copy selection part to clipboard");
            button5.Text = Localize("清空剪贴板", "Clear clipboard");
            button3.Text = Localize("最小化", "Minimize");
            button7.Text = Localize("退出", "Exit");

            replaceGroupBox.Text = Localize("查找与替换", "Find and replace");
            label2.Text = Localize("查找：", "Find:");
            label3.Text = Localize("替换为：", "Replace with:");
            buttonFindNext.Text = Localize("查找下一个", "Find next");
            buttonReplaceCurrent.Text = Localize("替换", "Replace");
            button6.Text = Localize("全部替换", "Replace all");

            toolsGroupBox.Text = Localize("文本处理", "Text processing");
            button8.Text = Localize("去所有空格", "Remove spaces");
            button12.Text = Localize("去空格和换行", "Remove spaces/lines");
            button18.Text = Localize("去每行前空格", "Trim line starts");
            button20.Text = Localize("删除空白行", "Remove blank lines");
            button13.Text = Localize("去行号", "Remove line numbers");
            button9.Text = Localize("去常见小标题", "Remove list prefixes");
            button21.Text = Localize("去数字小标题", "Remove numeric titles");
            button22.Text = Localize("去句首点号 .", "Remove leading dots");
            button19.Text = Localize("去句首连字符 -", "Remove leading dashes");
            button14.Text = Localize("去箭头符号 ->和>>>", "Remove arrows");
            button17.Text = Localize("添加行号", "Add line numbers");
            button23.Text = Localize("合并段内换行", "Join paragraph lines");
            buttonIndent2.Text = Localize("每行行首加 2 空格", "Indent 2 spaces");
            buttonIndent4.Text = Localize("每行行首加 4 空格", "Indent 4 spaces");
            buttonIndent8.Text = Localize("每行行首加 8 空格", "Indent 8 spaces");
            buttonIndent12.Text = Localize("每行行首加 12 空格", "Indent 12 spaces");
            button10.Text = Localize("所有字母大写", "All Letters Uppercase");
            button11.Text = Localize("所有字母小写", "All Letters Lowercase");
            button15.Text = Localize("每词首字母大写", "Title case");
            button16.Text = Localize("清空文本", "Clear editor");

            RefreshHistoryTabTitles();
            RefreshLockedAutomaticProcessingButtons();

            UpdateTextStatistics();
        }

        private void SetToolTips()
        {
            toolTip1.SetToolTip(
                buttonLanguage,
                Localize("切换为英文界面", "Switch to Simplified Chinese"));
            toolTip1.SetToolTip(
                buttonDeveloperApps,
                Localize(
                    "用默认浏览器打开 Alright Peaches Studio 的简体中文 Steam 搜索页面",
                    "Open the Alright Peaches Studio Steam page in your default browser"));
            toolTip1.SetToolTip(
                buttonLatestVersion,
                Localize(
                    "用默认浏览器打开 ClipEditor 的 GitHub 页面以查看最新版",
                    "Open the ClipEditor GitHub page to view the latest version"));
            toolTip1.SetToolTip(
                regularModeRadioButton,
                Localize(
                    "处理后的结果保留在文本框中，需要时手动复制",
                    "Keep processed text in the editor and copy it manually"));
            toolTip1.SetToolTip(
                directClipboardModeRadioButton,
                Localize(
                    "每次执行文本处理后，自动把完整结果写入剪贴板",
                    "Write the full result to the clipboard after each processing action"));
            toolTip1.SetToolTip(
                automaticProcessingModeRadioButton,
                Localize(
                    "自动启用实时监听；按所需执行顺序点击多个按钮进行锁定，再次点击可解锁；全部处理完成后写回剪贴板",
                    "Force live monitoring; click actions in execution order to lock them, click again to unlock, then write the final result to the clipboard"));
            toolTip1.SetToolTip(
                startupClipboardRadioButton,
                Localize(
                    "启动程序时读取一次剪贴板，之后不再自动跟随",
                    "Read the clipboard once at startup and do not follow later changes"));
            toolTip1.SetToolTip(
                liveClipboardRadioButton,
                Localize(
                    "剪贴板文字变化后自动更新文本框；剪贴板清空或变为非文本内容时，文本框也会清空",
                    "Update the editor after clipboard text changes; clear it when the clipboard is empty or non-text"));
            toolTip1.SetToolTip(
                textBox2,
                Localize(
                    "输入查找内容后按 Enter，或点击“查找下一个”；可用 &&& 分隔多个查找项",
                    "Enter search text, then press Enter or click Find next; use &&& to separate multiple items"));
            toolTip1.SetToolTip(
                textBox3,
                Localize(
                    "可用 &&& 输入与查找项一一对应的多个替换项；空项表示删除，整个替换框为空时全部删除",
                    "Use &&& for replacement items corresponding to Find; empty items delete matches, and an entirely empty box deletes all matches"));
            toolTip1.SetToolTip(
                buttonReplaceCurrent,
                Localize(
                    "替换最先出现的匹配项；使用 &&& 时按位置选择对应替换项",
                    "Replace the earliest match; with &&&, use its corresponding replacement item"));
            toolTip1.SetToolTip(
                button6,
                Localize(
                    "全部替换 &&& 分隔的各组对应内容；自动处理模式中点击可锁定当前规则，再次点击可解锁",
                    "Replace all corresponding &&& groups; in Automatic mode, click to lock the rule and click again to unlock"));
            toolTip1.SetToolTip(
                historyTabControl,
                Localize(
                    "剪贴板历史仅保留在本次运行中；点击标题切换，点击右侧 × 删除",
                    "Clipboard history lasts for this session only; click the title to switch or the × on the right to delete"));

            System.Windows.Forms.Control[] controls =
            {
                button1, button2, button3, button4, button5, button7,
                buttonFindNext,
                button8, button9, button10, button11, button12, button13,
                button14, button15, button16, button17, button18, button20,
                button21, buttonIndent2, buttonIndent4, buttonIndent8,
                buttonIndent12
            };

            foreach (System.Windows.Forms.Control control in controls)
            {
                toolTip1.SetToolTip(control, control.Text);
            }

            toolTip1.SetToolTip(
                button2,
                Localize(
                    "复制文本框中的全部内容；全局快捷键：" +
                    CopyAllHotKeyPrimaryText + " 或 " +
                    CopyAllHotKeySecondaryText +
                    "（程序在后台或最小化时也可使用）",
                    "Copy all text in the editor. Global hotkeys: " +
                    CopyAllHotKeyPrimaryText + " or " +
                    CopyAllHotKeySecondaryText +
                    " (work even when the app is in the background or minimized)"));
            toolTip1.SetToolTip(
                button19,
                Localize("移除每行句首的 - 符号", "Remove a leading - from each line"));
            toolTip1.SetToolTip(
                button22,
                Localize("移除每行句首的 . 符号", "Remove a leading . from each line"));
            toolTip1.SetToolTip(
                button23,
                Localize(
                    "合并段落内的换行，同时保留段落之间的空行",
                    "Join lines inside paragraphs while preserving blank lines between paragraphs"));
        }

        private void LoadLanguagePreference()
        {
            useEnglish = false;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    string value = key == null
                        ? null
                        : key.GetValue(RegistryLanguageValueName) as string;
                    useEnglish = string.Equals(
                        value,
                        "en",
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                // 注册表不可读时使用默认中文，不影响主功能启动。
                useEnglish = false;
            }
        }

        private bool SaveLanguagePreference()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    key.SetValue(
                        RegistryLanguageValueName,
                        useEnglish ? "en" : "zh-CN",
                        RegistryValueKind.String);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void LoadModePreference()
        {
            bool useDirectClipboardMode = false;
            bool useAutomaticProcessingMode = false;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    string value = key == null
                        ? null
                        : key.GetValue(RegistryModeValueName) as string;
                    useDirectClipboardMode = string.Equals(
                        value,
                        "direct",
                        StringComparison.OrdinalIgnoreCase);
                    useAutomaticProcessingMode = string.Equals(
                        value,
                        "automatic",
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                // 注册表不可读时回退到常规模式，不影响程序启动。
                useDirectClipboardMode = false;
                useAutomaticProcessingMode = false;
            }

            directClipboardModeRadioButton.Checked = useDirectClipboardMode;
            automaticProcessingModeRadioButton.Checked =
                useAutomaticProcessingMode;
            regularModeRadioButton.Checked =
                !useDirectClipboardMode && !useAutomaticProcessingMode;
        }

        private bool SaveModePreference()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    key.SetValue(
                        RegistryModeValueName,
                        automaticProcessingModeRadioButton.Checked
                            ? "automatic"
                            : directClipboardModeRadioButton.Checked
                                ? "direct"
                                : "normal",
                        RegistryValueKind.String);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void LoadClipboardWatchPreference()
        {
            bool useLiveMonitoring = false;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    string value = key == null
                        ? null
                        : key.GetValue(RegistryClipboardWatchValueName) as string;
                    useLiveMonitoring = string.Equals(
                        value,
                        "live",
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                // 注册表不可读时回退到仅启动时导入模式。
                useLiveMonitoring = false;
            }

            if (automaticProcessingModeRadioButton.Checked)
            {
                useLiveMonitoring = true;
            }

            liveClipboardRadioButton.Checked = useLiveMonitoring;
            startupClipboardRadioButton.Checked = !useLiveMonitoring;
        }

        private bool SaveClipboardWatchPreference()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    key.SetValue(
                        RegistryClipboardWatchValueName,
                        liveClipboardRadioButton.Checked
                            ? "live"
                            : "startup",
                        RegistryValueKind.String);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryFindEarliestMatch(
            string source,
            int startIndex,
            string[] searchTerms,
            StringComparison comparison,
            out int matchIndex,
            out int matchedTermIndex)
        {
            matchIndex = -1;
            matchedTermIndex = -1;
            if (string.IsNullOrEmpty(source) ||
                searchTerms == null ||
                searchTerms.Length == 0)
            {
                return false;
            }

            int safeStartIndex = Math.Max(
                0,
                Math.Min(startIndex, source.Length));
            for (int index = 0; index < searchTerms.Length; index++)
            {
                string searchTerm = searchTerms[index];
                if (string.IsNullOrEmpty(searchTerm))
                {
                    continue;
                }

                int candidateIndex = source.IndexOf(
                    searchTerm,
                    safeStartIndex,
                    comparison);
                if (candidateIndex >= 0 &&
                    (matchIndex < 0 || candidateIndex < matchIndex))
                {
                    matchIndex = candidateIndex;
                    matchedTermIndex = index;
                }
            }

            return matchIndex >= 0;
        }

        private static string ReplaceAllByRules(
            string source,
            ReplacementRule[] rules)
        {
            int ignoredReplacementCount;
            return ReplaceAllByRules(
                source,
                rules,
                out ignoredReplacementCount);
        }

        private static string ReplaceAllByRules(
            string source,
            ReplacementRule[] rules,
            out int replacementCount)
        {
            source = source ?? string.Empty;
            replacementCount = 0;
            if (source.Length == 0 || rules == null || rules.Length == 0)
            {
                return source;
            }

            string[] findTerms = rules
                .Select(rule => rule.FindText)
                .ToArray();
            StringBuilder result = new StringBuilder(source.Length);
            int sourceIndex = 0;

            while (sourceIndex < source.Length)
            {
                int matchIndex;
                int matchedRuleIndex;
                if (!TryFindEarliestMatch(
                    source,
                    sourceIndex,
                    findTerms,
                    StringComparison.Ordinal,
                    out matchIndex,
                    out matchedRuleIndex))
                {
                    result.Append(
                        source,
                        sourceIndex,
                        source.Length - sourceIndex);
                    break;
                }

                result.Append(
                    source,
                    sourceIndex,
                    matchIndex - sourceIndex);
                result.Append(rules[matchedRuleIndex].ReplacementText);
                sourceIndex = matchIndex +
                    rules[matchedRuleIndex].FindText.Length;
                replacementCount++;
            }

            return result.ToString();
        }

        private static string[] SplitLines(string value)
        {
            return Regex.Split(
                value ?? string.Empty,
                @"\r\n|\r|\n|\u0085|\u2028|\u2029");
        }

        private void NormalizeEditorLineEndingsIfNeeded()
        {
            string currentText = textBox1.Text;
            string normalizedText = NormalizeLineEndings(currentText);
            if (string.Equals(
                currentText,
                normalizedText,
                StringComparison.Ordinal))
            {
                return;
            }

            int selectionStart = Math.Min(
                textBox1.SelectionStart,
                currentText.Length);
            int selectionEnd = Math.Min(
                selectionStart + textBox1.SelectionLength,
                currentText.Length);
            int normalizedSelectionStart = NormalizeLineEndings(
                currentText.Substring(0, selectionStart)).Length;
            int normalizedSelectionEnd = NormalizeLineEndings(
                currentText.Substring(0, selectionEnd)).Length;

            normalizingEditorLineEndings = true;
            try
            {
                textBox1.Text = normalizedText;
                normalizedSelectionStart = Math.Min(
                    normalizedSelectionStart,
                    textBox1.TextLength);
                normalizedSelectionEnd = Math.Min(
                    normalizedSelectionEnd,
                    textBox1.TextLength);
                textBox1.Select(
                    normalizedSelectionStart,
                    Math.Max(
                        0,
                        normalizedSelectionEnd - normalizedSelectionStart));
            }
            finally
            {
                normalizingEditorLineEndings = false;
            }
        }

        private static string NormalizeLineEndings(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value ?? string.Empty;
            }

            bool requiresNormalization = false;
            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (character == '\r')
                {
                    if (index + 1 < value.Length && value[index + 1] == '\n')
                    {
                        index++;
                    }
                    else
                    {
                        requiresNormalization = true;
                        break;
                    }
                }
                else if (character == '\n' ||
                    character == '\u0085' ||
                    character == '\u2028' ||
                    character == '\u2029')
                {
                    requiresNormalization = true;
                    break;
                }
            }

            if (!requiresNormalization)
            {
                return value;
            }

            StringBuilder normalized = new StringBuilder(value.Length + 16);
            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (character == '\r')
                {
                    if (index + 1 < value.Length && value[index + 1] == '\n')
                    {
                        index++;
                    }

                    normalized.Append(Environment.NewLine);
                }
                else if (character == '\n' ||
                    character == '\u0085' ||
                    character == '\u2028' ||
                    character == '\u2029')
                {
                    normalized.Append(Environment.NewLine);
                }
                else
                {
                    normalized.Append(character);
                }
            }

            return normalized.ToString();
        }

        private static void FlushParagraph(
            ICollection<string> outputLines,
            StringBuilder paragraph)
        {
            if (paragraph.Length == 0)
            {
                return;
            }

            outputLines.Add(paragraph.ToString());
            paragraph.Clear();
        }
        // OCR uses a bundled local executable; no global hotkeys are registered.
        private Button ocrCaptureButton;
        private ComboBox ocrLanguageBox;
        private bool ocrBusy;
        private bool ocrClosing;
        private uint lastOcrImageSequence;
        private readonly object ocrProcessLock = new object();
        private OcrSession ocrSession;
        private volatile bool ocrCancelled;
        private volatile string ocrStage = "STARTING";
        private Label ocrStatusLabel;
        private ProgressBar ocrProgress;
        private Button ocrCancelButton;
        private ComboBox ocrProfileBox;
        private System.Windows.Forms.Timer ocrStatusTimer;
        private readonly Stopwatch ocrElapsed = new Stopwatch();

        private void InitializeOcrControls()
        {
            ocrCaptureButton = new Button { AutoSize = true, MinimumSize = new Size(130, 30) };
            ocrCaptureButton.Click += (s, e) => BeginCaptureOcr();
            ocrLanguageBox = new ComboBox { Width = 220, DropDownStyle = ComboBoxStyle.DropDown };
            ocrLanguageBox.Items.AddRange(new object[] {
                "ch | 简繁中文 / English / 日本語", "en | English", "korean | 한국어",
                "fr | Français", "de | Deutsch", "es | Español", "it | Italiano",
                "pt | Português", "nl | Nederlands", "pl | Polski", "ru | Русский",
                "uk | Українська", "ka | ქართული", "el | Ελληνικά", "th | ไทย",
                "vi | Tiếng Việt", "id | Indonesia", "ms | Melayu", "ar | العربية",
                "fa | فارسی", "hi | हिन्दी", "ta | தமிழ்", "te | తెలుగు", "tr | Türkçe" });
            ocrLanguageBox.Text = "ch | 简繁中文 / English / 日本語";
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    string saved = key == null ? null : key.GetValue("OcrLanguage") as string;
                    if (!string.IsNullOrWhiteSpace(saved)) ocrLanguageBox.Text = saved;
                }
            }
            catch (Exception) { /* OCR still works without a saved preference. */ }
            ocrLanguageBox.TextChanged += (s, e) => {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                        if (key != null) key.SetValue("OcrLanguage", ocrLanguageBox.Text);
                }
                catch (Exception) { }
            };
            clipboardPanel.Controls.Add(ocrCaptureButton);
            clipboardPanel.Controls.SetChildIndex(ocrCaptureButton, 0);
            clipboardPanel.Controls.Add(ocrLanguageBox);
            clipboardPanel.Controls.SetChildIndex(ocrLanguageBox, 1);
            ocrProfileBox = new ComboBox { Width = 160, DropDownStyle = ComboBoxStyle.DropDownList };
            ocrProfileBox.Items.AddRange(new object[] { "快速 / Fast", "高精度 / High accuracy" });
            ocrProfileBox.SelectedIndex = 0;
            clipboardPanel.Controls.Add(ocrProfileBox);
            clipboardPanel.Controls.SetChildIndex(ocrProfileBox, 2);
            FlowLayoutPanel status = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            ocrStatusLabel = new Label { AutoSize = true, ForeColor = Color.DarkBlue, Margin = new Padding(3, 6, 10, 3) };
            ocrProgress = new ProgressBar { Width = 120, Height = 20, Style = ProgressBarStyle.Marquee, Visible = false };
            ocrCancelButton = new Button { AutoSize = true, Visible = false };
            ocrCancelButton.Click += (sender, args) =>
            {
                ocrCancelled = true;
                ocrStage = "CANCELLING";
                ocrCancelButton.Enabled = false;
                StopOcrEngine();
            };
            status.Controls.Add(ocrStatusLabel);
            status.Controls.Add(ocrProgress);
            status.Controls.Add(ocrCancelButton);
            rootLayout.SuspendLayout();
            rootLayout.RowCount++;
            foreach (Control control in rootLayout.Controls)
            {
                int row = rootLayout.GetRow(control);
                if (row >= 1) rootLayout.SetRow(control, row + 1);
            }
            rootLayout.RowStyles.Insert(1, new RowStyle(SizeType.AutoSize));
            rootLayout.Controls.Add(status, 0, 1);
            rootLayout.ResumeLayout(true);
            ocrStatusTimer = new System.Windows.Forms.Timer(components) { Interval = 200 };
            ocrStatusTimer.Tick += (sender, args) => RefreshOcrProgress();
            UpdateOcrLanguage();
        }

        private void RefreshOcrProgress()
        {
            string stage = ocrStage == "RECOGNIZING" ? Localize("正在识别", "Recognizing") :
                ocrStage == "LOADING" ? Localize("正在加载模型", "Loading model") :
                ocrStage == "CANCELLING" ? Localize("正在取消", "Cancelling") :
                Localize("正在启动本地引擎", "Starting local engine");
            ocrStatusLabel.Text = stage + "… " + ocrElapsed.Elapsed.TotalSeconds.ToString("0.0") + " s";
        }

        private void UpdateOcrLanguage()
        {
            if (ocrCaptureButton == null) return;
            if (ocrStatusLabel != null && !ocrBusy) ocrStatusLabel.Text = Localize("OCR 就绪 · 本地识别", "OCR ready · Local recognition");
            if (ocrCancelButton != null) ocrCancelButton.Text = Localize("取消识别", "Cancel OCR");
            ocrCaptureButton.Text = Localize("OCR 截图 (F5–F8)", "OCR capture (F5–F8)");
            toolTip1.SetToolTip(ocrCaptureButton, Localize(
                "窗口内按 F5/F6/F7/F8，拖动框选；Esc 或右键取消。",
                "Press F5/F6/F7/F8 in this app, then drag a region. Esc/right-click cancels."));
            toolTip1.SetToolTip(ocrLanguageBox, Localize(
                "选择已随程序打包的 OCR 语言；模型在本地加载。",
                "Select a bundled OCR language; models load locally."));
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F5 || keyData == Keys.F6 || keyData == Keys.F7 || keyData == Keys.F8)
            {
                if (!ocrBusy) ocrCaptureButton.PerformClick();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            ocrClosing = true;
            ocrCancelled = true;
            if (ocrStatusTimer != null) ocrStatusTimer.Stop();
            StopOcrEngine();
            base.OnFormClosed(e);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        private void BeginCaptureOcr()
        {
            if (ocrBusy || ocrClosing) return;
            ocrBusy = true;
            ocrCaptureButton.Enabled = false;
            Hide();
            // Use a WinForms timer so capture stays on the UI thread without blocking it.
            System.Windows.Forms.Timer captureTimer = new System.Windows.Forms.Timer(components);
            captureTimer.Interval = 250;
            captureTimer.Tick += (sender, args) =>
            {
                captureTimer.Stop();
                captureTimer.Dispose();
                if (!ocrClosing && !IsDisposed) CaptureOcrAfterDelay();
            };
            captureTimer.Start();
        }

        private void CaptureOcrAfterDelay()
        {
            Bitmap crop = null;
            try
            {
                if (ocrClosing) return;
                IntPtr previousDpi = IntPtr.Zero;
                try
                {
                    try { previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4)); }
                    catch (EntryPointNotFoundException) { }
                    Rectangle desktop = SystemInformation.VirtualScreen;
                    using (Bitmap screen = new Bitmap(desktop.Width, desktop.Height))
                    {
                        using (Graphics g = Graphics.FromImage(screen))
                            g.CopyFromScreen(desktop.Location, Point.Empty, desktop.Size);
                        using (OcrSelectionForm overlay = new OcrSelectionForm(screen, desktop))
                        {
                            if (overlay.ShowDialog() == DialogResult.OK)
                                crop = screen.Clone(overlay.Selection, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        }
                    }
                }
                finally { if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi); }
            }
            catch (Exception ex) { if (!ocrClosing) MessageBox.Show(ex.Message, "OCR"); }
            finally
            {
                if (!ocrClosing) { Show(); Activate(); }
                ocrBusy = false;
                if (!ocrClosing) ocrCaptureButton.Enabled = true;
            }
            if (crop != null) BeginRecognizeOcr(crop, false, GetClipboardSequenceNumber(), false);
            else if (!ocrClosing && liveClipboardRadioButton.Checked) clipboardUpdateTimer.Start();
        }

        // Returns true for an image even while busy, so image data never clears the editor.
        private bool TryStartClipboardOcr(bool explicitRequest, bool fromMonitor)
        {
            try
            {
                uint sequence = GetClipboardSequenceNumber();
                Bitmap image = ExecuteClipboardOperation(() => {
                    if (!Clipboard.ContainsImage()) return null;
                    using (Image original = Clipboard.GetImage())
                        return original == null ? null : new Bitmap(original);
                });
                if (image == null) return false;
                if (ocrBusy || (!explicitRequest && sequence == lastOcrImageSequence))
                { image.Dispose(); return true; }
                if (sequence != GetClipboardSequenceNumber())
                { image.Dispose(); clipboardUpdateTimer.Start(); return true; }
                lastOcrImageSequence = sequence;
                ocrBusy = true;
                QueueClipboardOcr(image, sequence, fromMonitor);
                return true;
            }
            catch (ExternalException)
            {
                if (liveClipboardRadioButton.Checked) clipboardUpdateTimer.Start();
                return true;
            }
        }

        private void QueueClipboardOcr(Bitmap image, uint sequence, bool fromMonitor)
        {
            // Post after startup/history initialization and mode events have completed.
            try
            {
                BeginInvoke(new MethodInvoker(delegate
                {
                    if (ocrClosing || IsDisposed) { image.Dispose(); return; }
                    BeginRecognizeOcr(image, true, sequence, fromMonitor);
                }));
            }
            catch (InvalidOperationException)
            {
                image.Dispose();
                ocrBusy = false;
            }
        }

        private void ReportOcrError(Exception error, bool fromMonitor)
        {
            if (ocrClosing || IsDisposed) return;
            if (error is OperationCanceledException || ocrCancelled)
            {
                ocrStatusLabel.Text = Localize("OCR 已取消", "OCR cancelled");
                return;
            }
            ocrStatusLabel.Text = Localize("OCR 失败：", "OCR failed: ") + error.Message;
            ShowStatus(ocrStatusLabel.Text);
            if (!fromMonitor)
                MessageBox.Show(this, error.Message, "OCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void FinishOcr(Bitmap image, string folder, uint sequence)
        {
            image.Dispose();
            try { if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true); }
            catch (Exception) { }
            ocrBusy = false;
            if (!ocrClosing && !IsDisposed)
            {
                ocrCaptureButton.Enabled = true;
                ocrStatusTimer.Stop();
                ocrElapsed.Stop();
                ocrProgress.Visible = false;
                ocrCancelButton.Visible = false;
                ocrProfileBox.Enabled = true;
                ocrLanguageBox.Enabled = true;
                uint current = GetClipboardSequenceNumber();
                if (liveClipboardRadioButton.Checked && current != sequence && current != programmaticClipboardSequenceNumber)
                    clipboardUpdateTimer.Start();
            }
        }

        private void BeginRecognizeOcr(Bitmap image, bool fromClipboard, uint sequence, bool fromMonitor)
        {
            ocrBusy = true;
            ocrCancelled = false;
            ocrStage = "STARTING";
            ocrElapsed.Restart();
            ocrProgress.Visible = true;
            ocrCancelButton.Visible = true;
            ocrCancelButton.Enabled = true;
            ocrProfileBox.Enabled = false;
            ocrLanguageBox.Enabled = false;
            ocrStatusTimer.Start();
            RefreshOcrProgress();
            ocrCaptureButton.Enabled = false;
            string profile = ocrProfileBox.SelectedIndex == 1 ? "high" : "fast";
            string language = ocrLanguageBox.Text.Split('|')[0].Trim();
            string editorBefore = textBox1.Text;
            TabPage tabBefore = historyTabControl.SelectedTab;
            bool automatic = automaticProcessingModeRadioButton.Checked;
            bool direct = directClipboardModeRadioButton.Checked;
            AutomaticProcessingStep[] steps = lockedAutomaticProcessingSteps.ToArray();
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ClipEditorOCR-" + Guid.NewGuid().ToString("N"));
            System.ComponentModel.BackgroundWorker worker = new System.ComponentModel.BackgroundWorker();
            try
            {
                if (!Regex.IsMatch(language, @"^[a-zA-Z_]{2,24}$"))
                    throw new InvalidOperationException(Localize("请选择有效的 OCR 语言代码。", "Choose a valid OCR language code."));
                System.IO.Directory.CreateDirectory(folder);
                string input = System.IO.Path.Combine(folder, "capture.png");
                string output = System.IO.Path.Combine(folder, "result.txt");
                image.Save(input, System.Drawing.Imaging.ImageFormat.Png);
                ShowStatus(Localize("OCR 识别中；首次加载模型可能较慢…", "OCR running; first model load may take a while…"));
                worker.DoWork += (sender, args) =>
                {
                    // No control or clipboard access on this worker thread.
                    args.Result = RunPaddleOcr(input, output, language, profile);
                };
                worker.RunWorkerCompleted += (sender, args) =>
                {
                    // BackgroundWorker posts this completion back to the WinForms UI thread.
                    try
                    {
                        if (ocrCancelled) throw new OperationCanceledException();
                        if (args.Error != null) throw args.Error;
                        if (args.Cancelled) return;
                        string result = (string)args.Result;
                        if (ocrClosing || IsDisposed) return;
                        // Do not overwrite newer copies, edits, history selections or a newly selected mode.
                        if (sequence != GetClipboardSequenceNumber() || editorBefore != textBox1.Text ||
                            tabBefore != historyTabControl.SelectedTab ||
                            automatic != automaticProcessingModeRadioButton.Checked || direct != directClipboardModeRadioButton.Checked ||
                            (automatic && !steps.SequenceEqual(lockedAutomaticProcessingSteps)) ||
                            (fromMonitor && !liveClipboardRadioButton.Checked))
                        {
                            ocrStatusLabel.Text = Localize("OCR 结果已过期，保留较新内容", "OCR result discarded; newer content retained");
                            ShowStatus(ocrStatusLabel.Text);
                            return;
                        }
                        if (string.IsNullOrWhiteSpace(result))
                        { ocrStatusLabel.Text = Localize("OCR 未识别到文字，原内容保留。", "OCR found no text; existing content retained."); ShowStatus(ocrStatusLabel.Text); return; }
                        result = NormalizeLineEndings(result);
                        if (automatic)
                            foreach (AutomaticProcessingStep step in steps)
                                result = NormalizeLineEndings(step.ProcessingAction(result));
                        LoadClipboardTextIntoHistory(result, true);
                        if (fromClipboard || automatic || direct)
                        {
                            if (!TrySynchronizeClipboard(result)) { ocrStatusLabel.Text = Localize("识别完成，但写回剪贴板失败", "OCR complete; clipboard write failed"); return; }
                        }
                        ocrStatusLabel.Text = Localize("OCR 已完成，用时 ", "OCR complete in ") + ocrElapsed.Elapsed.TotalSeconds.ToString("0.0") + " s";
                        ShowStatus(ocrStatusLabel.Text);
                    }
                    catch (Exception ex) { ReportOcrError(ex, fromMonitor); }
                    finally
                    {
                        FinishOcr(image, folder, sequence);
                        worker.Dispose();
                    }
                };
                worker.RunWorkerAsync();
            }
            catch (Exception ex)
            {
                ReportOcrError(ex, fromMonitor);
                FinishOcr(image, folder, sequence);
                worker.Dispose();
            }
        }

        private sealed class OcrSession
        {
            public Process Process;
            public readonly Queue<string> Lines = new Queue<string>();
            public readonly StringBuilder Errors = new StringBuilder();
            public bool Ready;
        }

        private void StopOcrEngine()
        {
            lock (ocrProcessLock)
            {
                OcrSession session = ocrSession;
                ocrSession = null;
                if (session == null) return;
                try { if (!session.Process.HasExited) session.Process.Kill(); } catch (Exception) { }
                session.Process.Dispose();
                lock (session.Lines) { Monitor.PulseAll(session.Lines); }
            }
        }

        private OcrSession GetOcrSession()
        {
            lock (ocrProcessLock)
            {
                if (ocrClosing || ocrCancelled) throw new OperationCanceledException();
                if (ocrSession != null)
                {
                    if (!ocrSession.Process.HasExited) return ocrSession;
                    ocrSession.Process.Dispose();
                    ocrSession = null;
                }
                string root = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PaddleOCR");
                string executable = System.IO.Path.Combine(root, "ClipEditorOCR.exe");
                if (!System.IO.File.Exists(executable))
                    throw new System.IO.FileNotFoundException("Missing PaddleOCR\\ClipEditorOCR.exe. Copy the complete OCR release folder beside ClipEditor.exe.");
                if (!System.IO.File.Exists(System.IO.Path.Combine(root, "model_manifest.json")))
                    throw new System.IO.FileNotFoundException(Localize(
                        "请用新版脚本重新打包 OCR，并替换整个 PaddleOCR 文件夹；缺少 model_manifest.json。",
                        "Rebuild OCR with the new scripts and replace the whole PaddleOCR folder; model_manifest.json is missing."));
                ProcessStartInfo info = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = "--serve",
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                info.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                info.EnvironmentVariables["DISABLE_MODEL_SOURCE_CHECK"] = "True";
                info.EnvironmentVariables["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
                OcrSession session = new OcrSession { Process = new Process { StartInfo = info } };
                session.Process.OutputDataReceived += (sender, args) =>
                {
                    if (args.Data == null || !args.Data.StartsWith("CEOCR1\t", StringComparison.Ordinal)) return;
                    lock (session.Lines) { session.Lines.Enqueue(args.Data); Monitor.PulseAll(session.Lines); }
                };
                session.Process.ErrorDataReceived += (sender, args) =>
                {
                    if (args.Data == null) return;
                    lock (session.Errors)
                    {
                        session.Errors.AppendLine(args.Data);
                        if (session.Errors.Length > 2500) session.Errors.Remove(0, session.Errors.Length - 2500);
                    }
                };
                try
                {
                    session.Process.Start();
                    session.Process.BeginOutputReadLine();
                    session.Process.BeginErrorReadLine();
                    ocrSession = session;
                    return session;
                }
                catch
                {
                    try { if (!session.Process.HasExited) session.Process.Kill(); } catch (Exception) { }
                    session.Process.Dispose();
                    throw;
                }
            }
        }

        private string[] ReadOcrMessage(OcrSession session, Stopwatch timeout)
        {
            while (true)
            {
                if (ocrCancelled || ocrClosing) throw new OperationCanceledException();
                if (timeout.Elapsed.TotalMinutes > 10) throw new TimeoutException("OCR timed out after 10 minutes.");
                lock (session.Lines)
                {
                    if (session.Lines.Count > 0) return session.Lines.Dequeue().Split('\t');
                    Monitor.Wait(session.Lines, 100);
                }
                if (ocrCancelled || ocrClosing) throw new OperationCanceledException();
                if (session.Process.HasExited)
                {
                    session.Process.WaitForExit();
                    // Drain messages delivered just before process exit before reporting its failure.
                    lock (session.Lines)
                    {
                        if (session.Lines.Count > 0) return session.Lines.Dequeue().Split('\t');
                    }
                    lock (session.Errors) { throw new InvalidOperationException("OCR process exited. " + session.Errors.ToString()); }
                }
            }
        }

        private string RunPaddleOcr(string input, string output, string language, string profile)
        {
            try
            {
                OcrSession session = GetOcrSession();
                Stopwatch timeout = Stopwatch.StartNew();
                while (!session.Ready)
                {
                    string[] ready = ReadOcrMessage(session, timeout);
                    if (ready.Length >= 3 && ready[1] == "0" && ready[2] == "READY") session.Ready = true;
                }
                if (ocrCancelled || ocrClosing) throw new OperationCanceledException();
                string job = Guid.NewGuid().ToString("N");
                string request = "OCR\t" + job + "\t" + language + "\t" + profile + "\t" +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(input)) + "\t" +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(output));
                ocrStage = "LOADING";
                session.Process.StandardInput.WriteLine(request);
                session.Process.StandardInput.Flush();
                while (true)
                {
                    string[] reply = ReadOcrMessage(session, timeout);
                    if (reply.Length < 3 || reply[1] != job) continue;
                    if (reply[2] == "LOADING" || reply[2] == "RECOGNIZING") { ocrStage = reply[2]; continue; }
                    if (reply[2] == "OK") return System.IO.File.ReadAllText(output, Encoding.UTF8);
                    if (reply[2] == "ERROR")
                        throw new InvalidOperationException(reply.Length > 3 ? Encoding.UTF8.GetString(Convert.FromBase64String(reply[3])) : "OCR error");
                }
            }
            catch
            {
                StopOcrEngine();
                if (ocrCancelled || ocrClosing) throw new OperationCanceledException();
                throw;
            }
        }

        private sealed class OcrSelectionForm : Form
        {
            private readonly Bitmap screenshot;
            private Point start;
            private bool selecting;
            public Rectangle Selection { get; private set; }
            public OcrSelectionForm(Bitmap screenshot, Rectangle bounds)
            {
                this.screenshot = screenshot;
                AutoScaleMode = AutoScaleMode.None;
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
                TopMost = true;
                ShowInTaskbar = false;
                DoubleBuffered = true;
                KeyPreview = true;
                Cursor = Cursors.Cross;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.DrawImageUnscaled(screenshot, 0, 0);
                using (Brush dim = new SolidBrush(Color.FromArgb(100, Color.Black)))
                    e.Graphics.FillRectangle(dim, ClientRectangle);
                if (Selection.Width > 0 && Selection.Height > 0)
                {
                    e.Graphics.DrawImage(screenshot, Selection, Selection, GraphicsUnit.Pixel);
                    using (Pen border = new Pen(Color.DeepSkyBlue, 2)) e.Graphics.DrawRectangle(border, Selection);
                }
            }
            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right) { DialogResult = DialogResult.Cancel; return; }
                if (e.Button != MouseButtons.Left) return;
                start = e.Location; selecting = true; Capture = true;
            }
            private void SetSelection(Point end)
            {
                Selection = Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(
                    Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Max(start.X, end.X), Math.Max(start.Y, end.Y)));
                Invalidate();
            }
            protected override void OnMouseMove(MouseEventArgs e)
            { if (selecting) SetSelection(e.Location); }
            protected override void OnMouseUp(MouseEventArgs e)
            {
                if (!selecting || e.Button != MouseButtons.Left) return;
                SetSelection(e.Location); selecting = false; Capture = false;
                if (Selection.Width >= 3 && Selection.Height >= 3) DialogResult = DialogResult.OK;
            }
            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (keyData == Keys.Escape) { DialogResult = DialogResult.Cancel; return true; }
                return base.ProcessCmdKey(ref msg, keyData);
            }
        }
    }
}