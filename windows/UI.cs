using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PhoneTouchBridge
{
    // Click-through, never-activated outline of the touch area drawn over the emulator.
    internal sealed class OverlayForm : Form
    {
        private const int Pad = 3;
        private Native.RECT baseRect;
        private Native.RECT targetRect;

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.Magenta;
            TransparencyKey = Color.Magenta;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= (int)(Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT
                    | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                return p;
            }
        }

        public void ShowArea(MapResult map)
        {
            if (map == null)
            {
                if (Visible) Hide();
                return;
            }
            bool changed = !SameRect(baseRect, map.Base) || !SameRect(targetRect, map.Target);
            baseRect = map.Base;
            targetRect = map.Target;
            Rectangle bounds = Rectangle.FromLTRB(baseRect.Left - Pad, baseRect.Top - Pad,
                baseRect.Right + Pad, baseRect.Bottom + Pad);
            if (Bounds != bounds) Bounds = bounds;
            if (!Visible) Show();
            if (changed) Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int ox = baseRect.Left - Pad;
            int oy = baseRect.Top - Pad;
            using (Pen basePen = new Pen(Color.FromArgb(160, 160, 160), 1f))
            {
                basePen.DashStyle = DashStyle.Dash;
                e.Graphics.DrawRectangle(basePen, Pad - 1, Pad - 1,
                    baseRect.Right - baseRect.Left + 1, baseRect.Bottom - baseRect.Top + 1);
            }
            using (Pen targetPen = new Pen(Color.FromArgb(0, 200, 83), 3f))
            {
                e.Graphics.DrawRectangle(targetPen, targetRect.Left - ox - 1, targetRect.Top - oy - 1,
                    targetRect.Right - targetRect.Left + 1, targetRect.Bottom - targetRect.Top + 1);
            }
        }

        private static bool SameRect(Native.RECT a, Native.RECT b)
        {
            return a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly TargetSelection selection = new TargetSelection();
        private readonly WindowMapper uiMapper = new WindowMapper();
        private readonly OverlayForm overlay = new OverlayForm();
        private readonly Timer uiTimer = new Timer();
        private readonly BridgeWorker worker;
        private readonly double detectedAspect;
        private readonly StoredSettings stored;
        private volatile MappingSettings current;

        private readonly ComboBox windowList = new ComboBox();
        private readonly Button refreshButton = new Button();
        private readonly Button pickButton = new Button();
        private readonly CheckBox autoArea = new CheckBox();
        private readonly NumericUpDown marginLeft = new NumericUpDown();
        private readonly NumericUpDown marginTop = new NumericUpDown();
        private readonly NumericUpDown marginRight = new NumericUpDown();
        private readonly NumericUpDown marginBottom = new NumericUpDown();
        private readonly RadioButton modeStretch = new RadioButton();
        private readonly RadioButton modeFitTarget = new RadioButton();
        private readonly RadioButton modeCropPhone = new RadioButton();
        private readonly NumericUpDown phoneAspect = new NumericUpDown();
        private readonly CheckBox phoneAspectAuto = new CheckBox();
        private readonly CheckBox showOverlay = new CheckBox();
        private readonly Button resetButton = new Button();
        private readonly Label status = new Label();

        private bool loading;
        private DateTime pickUntilUtc = DateTime.MinValue;

        public MainForm(int port, double detectedAspect)
        {
            this.detectedAspect = detectedAspect > 0 ? detectedAspect : 20.0 / 9.0;
            stored = SettingsStore.Load();
            current = stored.Mapping.Clone();
            selection.Restore(stored.TargetProcess, stored.TargetTitle);
            worker = new BridgeWorker(port, selection, delegate { return current; });

            // Sizes below are written for 96 DPI and scaled to the monitor DPI on load.
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Phone Touch Bridge";
            Font = new Font("Malgun Gothic", 9f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BuildLayout();
            ResumeLayout(false);
            PerformLayout();
            LoadIntoControls();
            ApplyFromControls();

            uiTimer.Interval = 100;
            uiTimer.Tick += delegate { OnTick(); };
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RefreshWindowList();
            worker.Start();
            uiTimer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            uiTimer.Stop();
            SaveSettings();
            worker.Stop();
            overlay.Close();
            base.OnFormClosing(e);
        }

        private void BuildLayout()
        {
            TableLayoutPanel root = new TableLayoutPanel();
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.ColumnCount = 1;
            root.Padding = new Padding(10);
            root.Dock = DockStyle.Fill;

            FlowLayoutPanel targetRow = Row();
            targetRow.Controls.Add(Caption("대상 창"));
            windowList.DropDownStyle = ComboBoxStyle.DropDownList;
            windowList.Width = 380;
            windowList.DropDown += delegate { RefreshWindowList(); };
            windowList.SelectionChangeCommitted += delegate { OnWindowChosen(windowList.SelectedItem as WindowInfo); };
            targetRow.Controls.Add(windowList);
            refreshButton.Text = "새로고침";
            refreshButton.AutoSize = true;
            refreshButton.Click += delegate { RefreshWindowList(); };
            targetRow.Controls.Add(refreshButton);
            pickButton.Text = "클릭해서 선택";
            pickButton.AutoSize = true;
            pickButton.Click += delegate { pickUntilUtc = DateTime.UtcNow.AddSeconds(10); };
            targetRow.Controls.Add(pickButton);
            root.Controls.Add(targetRow);

            autoArea.Text = "안드로이드 화면 영역 자동 감지 (창 제목줄·도구 막대 제외)";
            autoArea.AutoSize = true;
            autoArea.CheckedChanged += delegate { ApplyFromControls(); };
            root.Controls.Add(autoArea);

            GroupBox marginGroup = Group("터치 범위 여백 (%)");
            FlowLayoutPanel marginRow = Row();
            AddMargin(marginRow, "왼쪽", marginLeft);
            AddMargin(marginRow, "위", marginTop);
            AddMargin(marginRow, "오른쪽", marginRight);
            AddMargin(marginRow, "아래", marginBottom);
            marginGroup.Controls.Add(marginRow);
            root.Controls.Add(marginGroup);

            GroupBox aspectGroup = Group("화면 비율");
            FlowLayoutPanel aspectColumn = new FlowLayoutPanel();
            aspectColumn.FlowDirection = FlowDirection.TopDown;
            aspectColumn.AutoSize = true;
            aspectColumn.Dock = DockStyle.Fill;
            aspectColumn.WrapContents = false;
            AddMode(aspectColumn, modeStretch, "늘리기 — 폰 화면 전체 사용, 비율이 다르면 늘어남");
            AddMode(aspectColumn, modeFitTarget, "비율 유지 — 에뮬레이터 화면 일부만 사용 (가장자리 일부는 닿지 않음)");
            AddMode(aspectColumn, modeCropPhone, "비율 유지 — 폰 화면 일부만 사용 (폰 가장자리 띠는 터치 무시)");
            FlowLayoutPanel aspectRow = Row();
            aspectRow.Controls.Add(Caption("폰 화면 비율 (가로÷세로)"));
            phoneAspect.DecimalPlaces = 3;
            phoneAspect.Minimum = 1.000m;
            phoneAspect.Maximum = 4.000m;
            phoneAspect.Increment = 0.010m;
            phoneAspect.Width = 70;
            phoneAspect.ValueChanged += delegate { ApplyFromControls(); };
            aspectRow.Controls.Add(phoneAspect);
            phoneAspectAuto.Text = "자동 (폰에서 읽은 값 " + detectedAspect.ToString("0.000") + ")";
            phoneAspectAuto.AutoSize = true;
            phoneAspectAuto.CheckedChanged += delegate { ApplyFromControls(); };
            aspectRow.Controls.Add(phoneAspectAuto);
            aspectColumn.Controls.Add(aspectRow);
            aspectGroup.Controls.Add(aspectColumn);
            root.Controls.Add(aspectGroup);

            FlowLayoutPanel bottomRow = Row();
            showOverlay.Text = "터치 영역 테두리 표시";
            showOverlay.AutoSize = true;
            showOverlay.CheckedChanged += delegate { ApplyFromControls(); };
            bottomRow.Controls.Add(showOverlay);
            resetButton.Text = "기본값으로";
            resetButton.AutoSize = true;
            resetButton.Click += delegate { ResetSettings(); };
            bottomRow.Controls.Add(resetButton);
            root.Controls.Add(bottomRow);

            status.AutoSize = true;
            status.MaximumSize = new Size(620, 0);
            status.Margin = new Padding(3, 8, 3, 3);
            root.Controls.Add(status);

            Controls.Add(root);
        }

        private static FlowLayoutPanel Row()
        {
            FlowLayoutPanel row = new FlowLayoutPanel();
            row.AutoSize = true;
            row.WrapContents = false;
            row.Dock = DockStyle.Fill;
            return row;
        }

        private static Label Caption(string text)
        {
            Label label = new Label();
            label.Text = text;
            label.AutoSize = true;
            label.Margin = new Padding(3, 7, 3, 3);
            return label;
        }

        private static GroupBox Group(string text)
        {
            GroupBox group = new GroupBox();
            group.Text = text;
            group.AutoSize = true;
            group.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            group.Dock = DockStyle.Fill;
            group.Padding = new Padding(8, 4, 8, 6);
            return group;
        }

        private void AddMargin(FlowLayoutPanel row, string caption, NumericUpDown box)
        {
            row.Controls.Add(Caption(caption));
            box.DecimalPlaces = 1;
            box.Minimum = 0;
            box.Maximum = (decimal)AreaLayout.MaxMarginTotal;
            box.Increment = 0.5m;
            box.Width = 60;
            box.ValueChanged += delegate { ApplyFromControls(); };
            row.Controls.Add(box);
        }

        private void AddMode(FlowLayoutPanel column, RadioButton button, string text)
        {
            button.Text = text;
            button.AutoSize = true;
            button.CheckedChanged += delegate { if (button.Checked) ApplyFromControls(); };
            column.Controls.Add(button);
        }

        private void LoadIntoControls()
        {
            loading = true;
            MappingSettings m = stored.Mapping;
            autoArea.Checked = m.AutoRenderArea;
            marginLeft.Value = ToDecimal(m.MarginLeft, marginLeft);
            marginTop.Value = ToDecimal(m.MarginTop, marginTop);
            marginRight.Value = ToDecimal(m.MarginRight, marginRight);
            marginBottom.Value = ToDecimal(m.MarginBottom, marginBottom);
            modeStretch.Checked = m.Mode == AspectMode.Stretch;
            modeFitTarget.Checked = m.Mode == AspectMode.FitTarget;
            modeCropPhone.Checked = m.Mode == AspectMode.CropPhone;
            bool auto = stored.PhoneAspectOverride <= 0;
            phoneAspectAuto.Checked = auto;
            phoneAspect.Value = ToDecimal(auto ? detectedAspect : stored.PhoneAspectOverride, phoneAspect);
            showOverlay.Checked = stored.ShowOverlay;
            loading = false;
        }

        private static decimal ToDecimal(double value, NumericUpDown box)
        {
            decimal d = (decimal)Math.Round(value, box.DecimalPlaces);
            return Math.Max(box.Minimum, Math.Min(box.Maximum, d));
        }

        private void ApplyFromControls()
        {
            if (loading) return;
            phoneAspect.Enabled = !phoneAspectAuto.Checked;
            if (phoneAspectAuto.Checked)
            {
                loading = true;
                phoneAspect.Value = ToDecimal(detectedAspect, phoneAspect);
                loading = false;
            }

            MappingSettings m = new MappingSettings();
            m.AutoRenderArea = autoArea.Checked;
            m.MarginLeft = (double)marginLeft.Value;
            m.MarginTop = (double)marginTop.Value;
            m.MarginRight = (double)marginRight.Value;
            m.MarginBottom = (double)marginBottom.Value;
            m.Mode = modeCropPhone.Checked ? AspectMode.CropPhone
                : modeFitTarget.Checked ? AspectMode.FitTarget : AspectMode.Stretch;
            m.PhoneAspect = phoneAspectAuto.Checked ? detectedAspect : (double)phoneAspect.Value;
            current = m;

            stored.Mapping = m.Clone();
            stored.PhoneAspectOverride = phoneAspectAuto.Checked ? 0 : (double)phoneAspect.Value;
            stored.ShowOverlay = showOverlay.Checked;
            SaveSettings();
        }

        private void ResetSettings()
        {
            StoredSettings defaults = new StoredSettings();
            stored.Mapping = defaults.Mapping;
            stored.PhoneAspectOverride = 0;
            stored.ShowOverlay = true;
            LoadIntoControls();
            ApplyFromControls();
        }

        private void SaveSettings()
        {
            stored.TargetProcess = selection.ProcessName;
            stored.TargetTitle = selection.Title;
            SettingsStore.Save(stored);
        }

        private void RefreshWindowList()
        {
            IntPtr selected = selection.Resolve();
            List<WindowInfo> windows = WindowInfo.ListCandidates();
            windowList.BeginUpdate();
            windowList.Items.Clear();
            foreach (WindowInfo info in windows)
            {
                windowList.Items.Add(info);
                if (info.Handle == selected) windowList.SelectedItem = info;
            }
            windowList.EndUpdate();
        }

        private void OnWindowChosen(WindowInfo info)
        {
            if (info == null) return;
            selection.Set(info);
            SaveSettings();
            Console.WriteLine("Target window: " + info);
        }

        private void OnTick()
        {
            if (DateTime.UtcNow < pickUntilUtc)
            {
                IntPtr foreground = Native.GetAncestor(Native.GetForegroundWindow(), Native.GA_ROOT);
                if (foreground != IntPtr.Zero && foreground != Handle && foreground != overlay.Handle)
                {
                    WindowInfo info = WindowInfo.Describe(foreground);
                    if (info != null && info.ProcessId != System.Diagnostics.Process.GetCurrentProcess().Id)
                    {
                        pickUntilUtc = DateTime.MinValue;
                        OnWindowChosen(info);
                        RefreshWindowList();
                    }
                }
            }

            MapResult map = uiMapper.Compute(selection.Resolve(), current);
            overlay.ShowArea(showOverlay.Checked ? map : null);
            UpdateStatus(map);
        }

        private void UpdateStatus(MapResult map)
        {
            List<string> lines = new List<string>();
            if (DateTime.UtcNow < pickUntilUtc)
                lines.Add("선택할 창을 클릭하세요… (" + Math.Ceiling((pickUntilUtc - DateTime.UtcNow).TotalSeconds) + "초)");

            BridgeState state = worker.State;
            lines.Add(state == BridgeState.WaitingForPhone
                ? "폰: 폰 앱 연결 대기 중 (포트 " + worker.Port + ")"
                : "폰: 연결됨");

            if (map == null)
            {
                lines.Add("대상: 없음 — 위에서 에뮬레이터 창을 선택하세요");
            }
            else
            {
                Native.RECT t = map.Target;
                string title = selection.Title ?? "";
                lines.Add(String.Format("대상: {0}  [{1},{2}  {3}×{4}]", title, t.Left, t.Top,
                    t.Right - t.Left, t.Bottom - t.Top));
                if (!map.UsesWholePhone)
                    lines.Add(String.Format("폰 사용 영역: 가운데 {0:0}% (나머지 띠는 터치 무시)",
                        map.PhoneW * map.PhoneH * 100));
            }

            if (state == BridgeState.TargetNotInFront)
                lines.Add("대상 창이 맨 앞에 없어 터치를 보내지 않는 중 — 에뮬레이터 창을 한 번 클릭하세요");
            else if (state == BridgeState.Active)
                lines.Add("터치 전달 중");

            string error = worker.LastError;
            if (!String.IsNullOrEmpty(error)) lines.Add("최근 오류: " + error);

            string text = String.Join(Environment.NewLine, lines.ToArray());
            if (status.Text != text) status.Text = text;
        }
    }
}
