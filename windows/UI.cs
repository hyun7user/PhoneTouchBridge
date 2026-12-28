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

        public static readonly Color Connected = Color.FromArgb(0, 200, 83);
        public static readonly Color Disconnected = Color.FromArgb(255, 61, 61);
        private Color color = Connected;
        // Screen x where the two sides of the phone band meet, or Int32.MinValue.
        private int seamX = Int32.MinValue;

        public void ShowArea(MapResult map, Color outline)
        {
            if (map == null)
            {
                if (Visible) Hide();
                return;
            }
            int seam = map.HasBand ? map.SeamScreenX : Int32.MinValue;
            bool changed = !SameRect(baseRect, map.Base) || !SameRect(targetRect, map.Target)
                || color != outline || seam != seamX;
            baseRect = map.Base;
            targetRect = map.Target;
            color = outline;
            seamX = seam;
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
            using (Pen targetPen = new Pen(color, 3f))
            {
                e.Graphics.DrawRectangle(targetPen, targetRect.Left - ox - 1, targetRect.Top - oy - 1,
                    targetRect.Right - targetRect.Left + 1, targetRect.Bottom - targetRect.Top + 1);
            }
            if (seamX != Int32.MinValue)
            {
                using (Pen seamPen = new Pen(color, 2f))
                {
                    seamPen.DashStyle = DashStyle.Dash;
                    e.Graphics.DrawLine(seamPen, seamX - ox, targetRect.Top - oy, seamX - ox, targetRect.Bottom - oy - 1);
                }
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
        // Phone screen ratio read over adb; 20:9 until the phone reports it.
        private double detectedAspect = 20.0 / 9.0;
        private readonly ConnectionManager connection;
        private readonly LogWriter log;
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
        private readonly CheckBox bandEnabled = new CheckBox();
        private readonly NumericUpDown bandCenter = new NumericUpDown();
        private readonly NumericUpDown bandWidth = new NumericUpDown();
        private readonly PhonePreview preview = new PhonePreview();
        private int captureCountdown;
        private readonly Button resetButton = new Button();
        private readonly Label status = new Label();
        private readonly RadioButton usbMode = new RadioButton();
        private readonly RadioButton wirelessMode = new RadioButton();
        private readonly Button reconnectButton = new Button();
        private readonly Label phoneStatus = new Label();
        private readonly TextBox logBox = new TextBox();
        private readonly CheckBox hapticsEnabled = new CheckBox();
        private readonly TextBox emulatorAdb = new TextBox();
        private readonly Label hapticsStatus = new Label();
        private readonly HapticRelay haptics;

        private bool loading;
        private DateTime pickUntilUtc = DateTime.MinValue;
        private bool lastPhoneConnected;
        private DateTime flashStartUtc = DateTime.MinValue;
        private Color flashColor = OverlayForm.Connected;

        public MainForm(int port, LogWriter log)
        {
            this.log = log;
            stored = SettingsStore.Load();
            current = stored.Mapping.Clone();
            selection.Restore(stored.TargetProcess, stored.TargetTitle);
            worker = new BridgeWorker(port, selection, delegate { return current; });
            connection = new ConnectionManager(port, stored, AskDownloadAdb);
            worker.ForwardReady = delegate { return connection.PhoneSerial != null; };
            connection.AspectDetected += delegate(double aspect)
            {
                BeginInvoke((Action)delegate { OnAspectDetected(aspect); });
            };
            connection.SettingsChanged += delegate { BeginInvoke((Action)SaveSettings); };
            haptics = new HapticRelay(delegate { return connection.AdbTool; },
                delegate { return connection.PhoneSerial; },
                delegate { return selection.ProcessName; },
                delegate { return worker.State == BridgeState.Active; },
                worker.SetVibration);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (ArgumentException) { }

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
            connection.Start(stored.Mode);
            if (stored.HapticsEnabled) haptics.Start(stored.EmulatorAdb);
            uiTimer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            uiTimer.Stop();
            SaveSettings();
            haptics.Stop();
            worker.Stop();
            connection.Shutdown();
            overlay.Close();
            base.OnFormClosing(e);
        }

        // Called on the connection thread; the dialog itself runs on the UI thread.
        private bool AskDownloadAdb()
        {
            bool answer = false;
            Invoke((Action)delegate
            {
                answer = MessageBox.Show(this,
                    "폰 연결에 필요한 adb(Android platform-tools)가 이 PC에 없습니다.\n\n"
                    + "구글 공식 주소에서 내려받을까요? (약 7MB)\n" + Adb.PlatformToolsUrl,
                    "adb 내려받기", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            });
            return answer;
        }

        private void OnAspectDetected(double aspect)
        {
            detectedAspect = aspect;
            phoneAspectAuto.Text = "자동 (폰에서 읽은 값 " + aspect.ToString("0.000") + ")";
            if (phoneAspectAuto.Checked) ApplyFromControls();
        }

        private void OnConnectionModeChanged()
        {
            if (loading) return;
            ConnectionMode mode = wirelessMode.Checked ? ConnectionMode.Wireless : ConnectionMode.Usb;
            if (mode == connection.Mode) return;
            stored.Mode = mode;
            SaveSettings();
            connection.Start(mode);
            worker.Disconnect();
        }

        private void BuildLayout()
        {
            TableLayoutPanel root = new TableLayoutPanel();
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.ColumnCount = 1;
            root.Padding = new Padding(10);
            root.Dock = DockStyle.Fill;

            GroupBox phoneGroup = Group("폰 연결");
            FlowLayoutPanel phoneColumn = new FlowLayoutPanel();
            phoneColumn.FlowDirection = FlowDirection.TopDown;
            phoneColumn.AutoSize = true;
            phoneColumn.Dock = DockStyle.Fill;
            phoneColumn.WrapContents = false;
            FlowLayoutPanel modeRow = Row();
            usbMode.Text = "USB (권장, 지연 적음)";
            usbMode.AutoSize = true;
            usbMode.CheckedChanged += delegate { if (usbMode.Checked) OnConnectionModeChanged(); };
            modeRow.Controls.Add(usbMode);
            wirelessMode.Text = "무선 (Wi-Fi, 처음 한 번은 USB 필요)";
            wirelessMode.AutoSize = true;
            wirelessMode.CheckedChanged += delegate { if (wirelessMode.Checked) OnConnectionModeChanged(); };
            modeRow.Controls.Add(wirelessMode);
            reconnectButton.Text = "다시 연결";
            reconnectButton.AutoSize = true;
            reconnectButton.Click += delegate { connection.Start(connection.Mode); worker.Disconnect(); };
            modeRow.Controls.Add(reconnectButton);
            phoneColumn.Controls.Add(modeRow);
            phoneStatus.AutoSize = true;
            phoneStatus.MaximumSize = new Size(600, 0);
            phoneStatus.Margin = new Padding(3, 2, 3, 3);
            phoneColumn.Controls.Add(phoneStatus);
            phoneGroup.Controls.Add(phoneColumn);
            root.Controls.Add(phoneGroup);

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

            GroupBox bandGroup = Group("폰 안 쓰는 띠 (세로)");
            FlowLayoutPanel bandRow = Row();
            bandEnabled.Text = "사용";
            bandEnabled.AutoSize = true;
            bandEnabled.Margin = new Padding(3, 6, 9, 3);
            bandEnabled.CheckedChanged += delegate { ApplyFromControls(); };
            bandRow.Controls.Add(bandEnabled);
            bandRow.Controls.Add(Caption("위치 (왼쪽 0 ~ 오른쪽 100%)"));
            SetUpPercent(bandCenter, 0, 100, 1m);
            bandRow.Controls.Add(bandCenter);
            bandRow.Controls.Add(Caption("폭 (%)"));
            SetUpPercent(bandWidth, 1, (decimal)MappingSettings.MaxBandWidth, 1m);
            bandRow.Controls.Add(bandWidth);
            FlowLayoutPanel bandColumn = new FlowLayoutPanel();
            bandColumn.FlowDirection = FlowDirection.TopDown;
            bandColumn.AutoSize = true;
            bandColumn.Dock = DockStyle.Fill;
            bandColumn.WrapContents = false;
            bandColumn.Controls.Add(bandRow);
            bandColumn.Controls.Add(Caption("폰 화면 미리보기 (에뮬레이터 화면을 폰 위치에 맞춰 표시)"));
            preview.Size = new Size(400, 180);
            preview.Margin = new Padding(3, 0, 3, 3);
            preview.BandCenterDragged += delegate(double center)
            {
                bandCenter.Value = ToDecimal(center, bandCenter);
            };
            preview.BandWidthWheel += delegate(int step)
            {
                bandWidth.Value = Math.Max(bandWidth.Minimum, Math.Min(bandWidth.Maximum, bandWidth.Value + step));
            };
            bandColumn.Controls.Add(preview);
            bandGroup.Controls.Add(bandColumn);
            root.Controls.Add(bandGroup);

            GroupBox hapticsGroup = Group("진동 (에뮬레이터 → 폰)");
            FlowLayoutPanel hapticsColumn = new FlowLayoutPanel();
            hapticsColumn.FlowDirection = FlowDirection.TopDown;
            hapticsColumn.AutoSize = true;
            hapticsColumn.Dock = DockStyle.Fill;
            hapticsColumn.WrapContents = false;
            FlowLayoutPanel hapticsRow = Row();
            hapticsEnabled.Text = "게임 진동을 폰으로 전달";
            hapticsEnabled.AutoSize = true;
            hapticsEnabled.Margin = new Padding(3, 6, 9, 3);
            hapticsEnabled.CheckedChanged += delegate { OnHapticsChanged(); };
            hapticsRow.Controls.Add(hapticsEnabled);
            hapticsRow.Controls.Add(Caption("에뮬레이터 adb 주소 (비우면 자동)"));
            emulatorAdb.Width = 130;
            emulatorAdb.Margin = new Padding(3, 4, 3, 3);
            emulatorAdb.Leave += delegate { OnHapticsChanged(); };
            emulatorAdb.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) OnHapticsChanged();
            };
            hapticsRow.Controls.Add(emulatorAdb);
            hapticsColumn.Controls.Add(hapticsRow);
            hapticsStatus.AutoSize = true;
            hapticsStatus.MaximumSize = new Size(600, 0);
            hapticsStatus.Margin = new Padding(3, 2, 3, 3);
            hapticsColumn.Controls.Add(hapticsStatus);
            hapticsGroup.Controls.Add(hapticsColumn);
            root.Controls.Add(hapticsGroup);

            FlowLayoutPanel bottomRow = Row();
            showOverlay.Text = "터치 영역 계속 표시 (범위 조절할 때)";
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

            logBox.Multiline = true;
            logBox.ReadOnly = true;
            logBox.ScrollBars = ScrollBars.Vertical;
            logBox.WordWrap = true;
            logBox.Size = new Size(620, 90);
            logBox.Font = new Font("Consolas", 8.25f);
            logBox.Margin = new Padding(3, 6, 3, 3);
            root.Controls.Add(logBox);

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

        private void SetUpPercent(NumericUpDown box, decimal min, decimal max, decimal step)
        {
            box.DecimalPlaces = 1;
            box.Minimum = min;
            box.Maximum = max;
            box.Increment = step;
            box.Width = 60;
            box.ValueChanged += delegate { ApplyFromControls(); };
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
            bandEnabled.Checked = m.BandEnabled;
            bandCenter.Value = ToDecimal(m.BandCenter, bandCenter);
            bandWidth.Value = ToDecimal(m.BandWidth, bandWidth);
            showOverlay.Checked = stored.ShowOverlay;
            usbMode.Checked = stored.Mode == ConnectionMode.Usb;
            wirelessMode.Checked = stored.Mode == ConnectionMode.Wireless;
            hapticsEnabled.Checked = stored.HapticsEnabled;
            emulatorAdb.Text = stored.EmulatorAdb ?? "";
            loading = false;
        }

        // Off stops the relay thread and its adb shell entirely.
        private void OnHapticsChanged()
        {
            if (loading) return;
            string address = emulatorAdb.Text.Trim();
            bool changed = hapticsEnabled.Checked != stored.HapticsEnabled || address != (stored.EmulatorAdb ?? "");
            if (!changed) return;
            stored.HapticsEnabled = hapticsEnabled.Checked;
            stored.EmulatorAdb = address;
            SaveSettings();
            if (stored.HapticsEnabled) haptics.Start(address);
            else haptics.Stop();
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
            m.BandEnabled = bandEnabled.Checked;
            m.BandCenter = (double)bandCenter.Value;
            m.BandWidth = (double)bandWidth.Value;
            bandCenter.Enabled = bandWidth.Enabled = bandEnabled.Checked;
            // Preview keeps the phone's shape at the current (DPI-scaled) width.
            int previewHeight = (int)Math.Round(preview.Width / Math.Max(1.0, m.PhoneAspect));
            if (preview.Height != previewHeight) preview.Height = previewHeight;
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
            stored.ShowOverlay = false;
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
            bool phoneConnected = worker.State != BridgeState.WaitingForPhone;
            if (phoneConnected != lastPhoneConnected)
            {
                lastPhoneConnected = phoneConnected;
                flashStartUtc = DateTime.UtcNow;
                flashColor = phoneConnected ? OverlayForm.Connected : OverlayForm.Disconnected;
            }
            if (IsFlashOn())
                overlay.ShowArea(map, flashColor);
            else
                overlay.ShowArea(showOverlay.Checked ? map : null,
                    phoneConnected ? OverlayForm.Connected : OverlayForm.Disconnected);
            preview.SetState(map, current, worker.LiveContacts);
            // Refresh the emulator picture twice a second, only while this window is in use.
            if (--captureCountdown <= 0 && Form.ActiveForm == this)
            {
                captureCountdown = 5;
                preview.CaptureEmulator();
            }
            UpdateStatus(map);
        }

        // Two blinks after a connect/disconnect: on 0-300 ms, off, on 500-800 ms.
        private bool IsFlashOn()
        {
            if (flashStartUtc == DateTime.MinValue) return false;
            double ms = (DateTime.UtcNow - flashStartUtc).TotalMilliseconds;
            if (ms >= 800) flashStartUtc = DateTime.MinValue;
            return (ms >= 0 && ms < 300) || (ms >= 500 && ms < 800);
        }

        private void UpdateStatus(MapResult map)
        {
            List<string> lines = new List<string>();
            if (DateTime.UtcNow < pickUntilUtc)
                lines.Add("선택할 창을 클릭하세요… (" + Math.Ceiling((pickUntilUtc - DateTime.UtcNow).TotalSeconds) + "초)");

            BridgeState state = worker.State;
            string phoneText = connection.Status;
            if (connection.PhoneSerial != null)
                phoneText += state == BridgeState.WaitingForPhone ? " · 폰 앱 응답 대기 중" : " · 폰 앱 연결됨";
            if (phoneStatus.Text != phoneText) phoneStatus.Text = phoneText;
            string hapticsText = stored.HapticsEnabled ? haptics.Status : "꺼짐 (감시하지 않아 자원을 쓰지 않음)";
            if (hapticsStatus.Text != hapticsText) hapticsStatus.Text = hapticsText;

            string logLine;
            bool appended = false;
            while (log != null && log.TryTake(out logLine))
            {
                logBox.AppendText((logBox.TextLength > 0 ? Environment.NewLine : "") + logLine);
                appended = true;
            }
            if (appended && logBox.Lines.Length > 300)
            {
                string[] keep = new string[200];
                Array.Copy(logBox.Lines, logBox.Lines.Length - 200, keep, 0, 200);
                logBox.Lines = keep;
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }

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
                {
                    double used = map.PhoneW * map.PhoneH * (1 - (map.BandEnd - map.BandStart)) * 100;
                    string where = map.HasBand
                        ? String.Format("세로 띠 {0:0}~{1:0}% 제외", map.BandStart * 100, map.BandEnd * 100)
                        : "가운데만";
                    lines.Add(String.Format("폰 사용 영역: {0:0}% ({1}, 나머지는 터치 무시)", used, where));
                }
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
