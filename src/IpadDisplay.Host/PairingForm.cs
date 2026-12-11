using System.Drawing;
using IpadDisplay.Core.Security;

namespace IpadDisplay.Host;

/// <summary>
/// "A new iPad wants to connect" (D1): shows the same six-digit code as the iPad, so the user can check it is their
/// own iPad before allowing it. Closes itself when the request ends elsewhere (timeout, iPad went away).
/// </summary>
internal sealed class PairingForm : Form
{
    private readonly PairingRequest _request;
    private readonly Label _remaining = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 6, 3, 3) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    public PairingForm(PairingRequest request, Action<string> approve, Action<string> deny)
    {
        _request = request;
        Text = "iPad Display — 새 iPad 연결 요청";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10f);
        Padding = new Padding(16);

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        root.Controls.Add(new Label
        {
            Text = "새 iPad가 이 PC의 화면을 보고 조작하려고 합니다.\niPad 화면에 보이는 코드가 아래와 같을 때만 허용하세요.",
            AutoSize = true,
            MaximumSize = new Size(420, 0),
            Margin = new Padding(3, 0, 3, 12),
        });
        root.Controls.Add(new Label
        {
            Text = request.DisplayCode,
            AutoSize = true,
            Font = new Font("Consolas", 30f, FontStyle.Bold),
            Anchor = AnchorStyles.None,
            Margin = new Padding(3, 4, 3, 8),
        });
        root.Controls.Add(new Label { Text = $"주소: {request.Address}", AutoSize = true, Margin = new Padding(3, 4, 3, 0) });
        root.Controls.Add(_remaining);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 14, 0, 0) };
        var allow = new Button { Text = "허용", AutoSize = true, MinimumSize = new Size(96, 32) };
        var refuse = new Button { Text = "거부", AutoSize = true, MinimumSize = new Size(96, 32) };
        allow.Click += (_, _) => { Decided = true; approve(request.DeviceId); Close(); };
        refuse.Click += (_, _) => { Decided = true; deny(request.DeviceId); Close(); };
        buttons.Controls.Add(allow);
        buttons.Controls.Add(refuse);
        root.Controls.Add(buttons);
        Controls.Add(root);
        // Enter must not allow by accident: no AcceptButton. Esc / closing the window denies.
        CancelButton = refuse;
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing && !Decided) deny(request.DeviceId);
        };

        _timer.Tick += (_, _) => UpdateRemaining();
        UpdateRemaining();
        _timer.Start();
    }

    public string DeviceId => _request.DeviceId;

    /// <summary>Set when a button was pressed or the request ended elsewhere, so closing does not deny again.</summary>
    public bool Decided { get; set; }

    private void UpdateRemaining()
    {
        var left = _request.ExpiresAt - DateTime.Now;
        _remaining.Text = left > TimeSpan.Zero ? $"{(int)left.TotalSeconds}초 안에 응답하지 않으면 거부됩니다." : "시간이 지났습니다.";
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();
        System.Media.SystemSounds.Asterisk.Play();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        base.OnFormClosed(e);
    }
}
