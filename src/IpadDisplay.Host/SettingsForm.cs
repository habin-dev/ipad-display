using System.Drawing;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Security;

namespace IpadDisplay.Host;

/// <summary>What changed when the user pressed Apply.</summary>
internal sealed record SettingsApplied(bool CaptureChanged, bool FrameRateChanged, bool StartupChanged);

/// <summary>
/// P4 settings window: quality preset, frame rate (120 Hz experiment), codec, capture monitor, virtual display,
/// input and start-up. Edits a copy and writes it into the live options on Apply.
/// </summary>
internal sealed class SettingsForm : Form
{
    private readonly HostOptions _options;
    private readonly Func<IReadOnlyList<DisplayOutput>> _displays;
    private readonly Func<string> _status;
    private readonly Action<SettingsApplied> _applied;
    private readonly Func<IReadOnlyList<PairedDevice>>? _devices;
    private readonly Func<string, bool>? _revoke;
    private readonly ListView _deviceList = new()
    {
        View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, MultiSelect = false,
        Width = 520, Height = 96, Margin = new Padding(3, 3, 3, 3),
    };
    private readonly Button _revokeButton = new() { Text = "허용 해제", AutoSize = true, Enabled = false, Margin = new Padding(3, 3, 3, 3) };

    private readonly ComboBox _preset = Combo();
    private readonly NumericUpDown _quality = Number(10, 35);
    private readonly NumericUpDown _bitrate = Number(5, 150);
    private readonly ComboBox _fps = Combo();
    private readonly ComboBox _codec = Combo();
    private readonly ComboBox _display = Combo();
    private readonly CheckBox _manageVirtual = Check("iPad가 연결된 동안에만 가상 모니터 사용");
    private readonly NumericUpDown _offDelay = Number(0, 300);
    private readonly CheckBox _autoRes = Check("가상 모니터 해상도를 iPad에 자동으로 맞춤");
    private readonly CheckBox _input = Check("iPad 터치로 PC 조작");
    private readonly CheckBox _pen = Check("애플 펜슬을 펜으로 (필압·기울기)");
    private readonly CheckBox _startup = Check("Windows 시작 시 자동 실행");
    private readonly CheckBox _updates = Check("새 버전이 나오면 알림 (하루 한 번 GitHub 확인)");
    private readonly Label _statusLabel = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 8, 3, 3) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    private static readonly (string Key, string Text)[] PresetItems =
    {
        ("sharp", "선명 — 글자 우선 (유선·좋은 Wi-Fi, 최대 60 Mbit/s)"),
        ("balanced", "균형 — 기본 (최대 30 Mbit/s)"),
        ("saver", "절약 — Wi-Fi가 약할 때 (최대 12 Mbit/s)"),
        ("custom", "직접 설정"),
    };

    private static readonly (int Fps, string Text)[] FpsItems = { (60, "60 fps"), (120, "120 fps (실험)") };
    private static readonly (string Key, string Text)[] CodecItems = { ("auto", "자동 (HEVC 우선)"), ("hevc", "HEVC"), ("h264", "H.264") };
    private readonly List<string> _displayKeys = new();

    public SettingsForm(HostOptions options, Func<IReadOnlyList<DisplayOutput>> displays, Func<string> status, Action<SettingsApplied> applied,
        Func<IReadOnlyList<PairedDevice>>? devices = null, Func<string, bool>? revoke = null)
    {
        _devices = devices;
        _revoke = revoke;
        _options = options;
        _displays = displays;
        _status = status;
        _applied = applied;

        Text = "iPad Display 설정";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5f);
        Padding = new Padding(12);

        foreach (var (_, text) in PresetItems) _preset.Items.Add(text);
        foreach (var (_, text) in FpsItems) _fps.Items.Add(text);
        foreach (var (_, text) in CodecItems) _codec.Items.Add(text);
        _preset.SelectedIndexChanged += (_, _) => SyncPresetFields();
        _manageVirtual.CheckedChanged += (_, _) => _offDelay.Enabled = _manageVirtual.Checked;

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        root.Controls.Add(Group("화면 품질",
            Row("화질", _preset),
            Row("화질 값 (낮을수록 선명)", _quality),
            Row("비트레이트 상한 (Mbit/s)", _bitrate),
            Row("프레임레이트", _fps),
            Row("코덱", _codec)));
        root.Controls.Add(Group("모니터",
            Row("캡처할 모니터", _display),
            Full(_manageVirtual),
            Row("iPad가 끊긴 뒤 끄기까지 (초)", _offDelay),
            Full(_autoRes)));
        root.Controls.Add(Group("입력", Full(_input), Full(_pen)));
        if (devices != null)
        {
            _deviceList.Columns.Add("iPad", 200);
            _deviceList.Columns.Add("허용한 날", 130);
            _deviceList.Columns.Add("마지막 연결", 170);
            _deviceList.SelectedIndexChanged += (_, _) => _revokeButton.Enabled = _deviceList.SelectedItems.Count == 1;
            _revokeButton.Click += (_, _) => RevokeSelected();
            var hint = new Label
            {
                Text = "처음 연결하는 iPad는 이 PC에서 허용해야 화면을 보거나 조작할 수 있습니다.",
                AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 3, 3, 3),
            };
            root.Controls.Add(Group("허용한 iPad", Full(hint), Full(_deviceList), Full(_revokeButton)));
            LoadDevices();
        }
        root.Controls.Add(Group("시작", Full(_startup), Full(_updates)));
        root.Controls.Add(_statusLabel);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0) };
        // Shown modeless (Show, not ShowDialog), so DialogResult alone would not close it.
        var close = new Button { Text = "닫기", AutoSize = true };
        close.Click += (_, _) => Close();
        var apply = new Button { Text = "적용", AutoSize = true };
        var defaults = new Button { Text = "기본값", AutoSize = true };
        apply.Click += (_, _) => Apply();
        defaults.Click += (_, _) => LoadValues(new HostOptions().Normalize());
        buttons.Controls.Add(close);
        buttons.Controls.Add(apply);
        buttons.Controls.Add(defaults);
        root.Controls.Add(buttons);
        Controls.Add(root);
        AcceptButton = apply;
        CancelButton = close;

        LoadValues(options);
        _timer.Tick += (_, _) => _statusLabel.Text = _status();
        _statusLabel.Text = _status();
        _timer.Start();
    }

    private void LoadValues(HostOptions o)
    {
        _preset.SelectedIndex = Math.Max(0, Array.FindIndex(PresetItems, p => p.Key == o.QualityPreset));
        _quality.Value = Math.Clamp(o.Quality, (int)_quality.Minimum, (int)_quality.Maximum);
        _bitrate.Value = Math.Clamp(o.BitrateMbps, (int)_bitrate.Minimum, (int)_bitrate.Maximum);
        _fps.SelectedIndex = o.FrameRate >= 100 ? 1 : 0;
        _codec.SelectedIndex = Math.Max(0, Array.FindIndex(CodecItems, c => c.Key == o.Codec));

        _display.Items.Clear();
        _displayKeys.Clear();
        void AddDisplay(string key, string text) { _displayKeys.Add(key); _display.Items.Add(text); }
        AddDisplay("auto", "자동 (가상 모니터 우선, 없으면 주 모니터)");
        AddDisplay("primary", "주 모니터 (미러링)");
        IReadOnlyList<DisplayOutput> list;
        try { list = _displays(); } catch { list = Array.Empty<DisplayOutput>(); }
        foreach (var d in list)
            AddDisplay(d.ShortName, $"{d.ShortName}  {d.Width}x{d.Height}@{d.RefreshHz}Hz{(d.IsVirtual ? "  가상" : "")}{(d.Primary ? "  주 모니터" : "")}");
        var idx = _displayKeys.FindIndex(k => string.Equals(k, o.Display, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) { AddDisplay(o.Display, o.Display + " (지금 없음)"); idx = _displayKeys.Count - 1; }
        _display.SelectedIndex = idx;

        _manageVirtual.Checked = o.ManageVirtualDisplay;
        _offDelay.Value = Math.Clamp(o.VirtualDisplayOffDelaySeconds, (int)_offDelay.Minimum, (int)_offDelay.Maximum);
        _offDelay.Enabled = o.ManageVirtualDisplay;
        _autoRes.Checked = o.AutoResolution;
        _input.Checked = o.AllowInput;
        _pen.Checked = o.PenMode == "pen";
        _startup.Checked = o.StartWithWindows;
        _updates.Checked = o.CheckForUpdates;
        SyncPresetFields();
    }

    /// <summary>Preset selected: show its values read-only; "custom": make them editable.</summary>
    private void SyncPresetFields()
    {
        var key = PresetItems[Math.Max(0, _preset.SelectedIndex)].Key;
        var custom = key == "custom";
        _quality.Enabled = _bitrate.Enabled = custom;
        if (!custom && HostOptions.Presets.TryGetValue(key, out var p))
        {
            _quality.Value = p.Quality;
            _bitrate.Value = p.BitrateMbps;
        }
    }

    private void Apply()
    {
        var o = _options;
        var before = (o.EffectiveQuality, o.EffectiveBitrateMbps, o.FrameRate, o.Codec, o.Display);
        var startupBefore = o.StartWithWindows;

        o.QualityPreset = PresetItems[_preset.SelectedIndex].Key;
        if (o.QualityPreset == "custom")
        {
            o.Quality = (int)_quality.Value;
            o.BitrateMbps = (int)_bitrate.Value;
        }
        o.FrameRate = FpsItems[_fps.SelectedIndex].Fps;
        o.Codec = CodecItems[_codec.SelectedIndex].Key;
        o.Display = _displayKeys[_display.SelectedIndex];
        o.ManageVirtualDisplay = _manageVirtual.Checked;
        o.VirtualDisplayOffDelaySeconds = (int)_offDelay.Value;
        o.AutoResolution = _autoRes.Checked;
        o.AllowInput = _input.Checked;
        o.PenMode = _pen.Checked ? "pen" : "mouse";
        o.StartWithWindows = _startup.Checked;
        o.CheckForUpdates = _updates.Checked;
        o.Normalize();

        var after = (o.EffectiveQuality, o.EffectiveBitrateMbps, o.FrameRate, o.Codec, o.Display);
        _applied(new SettingsApplied(before != after, before.FrameRate != after.FrameRate, startupBefore != o.StartWithWindows));
        _statusLabel.Text = "적용했습니다. " + _status();
    }

    private void LoadDevices()
    {
        if (_devices == null) return;
        _deviceList.Items.Clear();
        IReadOnlyList<PairedDevice> list;
        try { list = _devices(); } catch { list = Array.Empty<PairedDevice>(); }
        foreach (var d in list)
        {
            var item = new ListViewItem(new[] { d.Name, d.ApprovedAt.ToString("yyyy-MM-dd"), d.LastSeenAt.ToString("yyyy-MM-dd HH:mm") }) { Tag = d.Id };
            _deviceList.Items.Add(item);
        }
        if (list.Count == 0) _deviceList.Items.Add(new ListViewItem(new[] { "(아직 없음)", "", "" }) { ForeColor = SystemColors.GrayText });
        _revokeButton.Enabled = false;
    }

    private void RevokeSelected()
    {
        if (_deviceList.SelectedItems.Count != 1 || _deviceList.SelectedItems[0].Tag is not string id) return;
        var name = _deviceList.SelectedItems[0].Text;
        var answer = MessageBox.Show(this, $"{name}의 연결 허용을 해제할까요?\n\n연결되어 있으면 바로 끊기고, 다시 쓰려면 PC에서 다시 허용해야 합니다.",
            "iPad Display", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;
        _revoke?.Invoke(id);
        LoadDevices();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        base.OnFormClosed(e);
    }

    // ---------------------------------------------------------------- layout helpers

    private static ComboBox Combo() => new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360, Margin = new Padding(3, 3, 3, 3) };

    private static NumericUpDown Number(int min, int max) => new() { Minimum = min, Maximum = max, Width = 80, Margin = new Padding(3, 3, 3, 3) };

    private static CheckBox Check(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 4, 3, 4) };

    private static Control[] Row(string label, Control field) =>
        new Control[] { new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 12, 3) }, field };

    private static Control[] Full(Control c) => new[] { c };

    private static GroupBox Group(string title, params Control[][] rows)
    {
        var table = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(4, 2, 4, 4) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var row in rows)
        {
            var r = table.RowCount++;
            if (row.Length == 1)
            {
                table.Controls.Add(row[0], 0, r);
                table.SetColumnSpan(row[0], 2);
            }
            else
            {
                table.Controls.Add(row[0], 0, r);
                table.Controls.Add(row[1], 1, r);
            }
        }
        var box = new GroupBox { Text = title, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), Margin = new Padding(0, 0, 0, 8) };
        box.Controls.Add(table);
        return box;
    }
}
