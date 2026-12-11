using System.Drawing;
using IpadDisplay.Core.Web;

namespace IpadDisplay.Host;

/// <summary>
/// "Connect an iPad" (D3): a QR code for the setup page plus live progress of the iPad going through the steps,
/// so first-time setup needs no typing of addresses.
/// </summary>
internal sealed class ConnectForm : Form
{
    private readonly int _httpPort;
    private readonly Func<(SetupProgress.Step Step, string? Address)> _progress;
    private readonly Func<int> _approvedDevices;
    private readonly Func<int> _connectedClients;
    private readonly ComboBox _address = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, Margin = new Padding(3, 3, 3, 3) };
    private readonly PictureBox _qr = new() { SizeMode = PictureBoxSizeMode.Zoom, Width = 240, Height = 240, Margin = new Padding(3, 3, 16, 3), BackColor = Color.White };
    private readonly TextBox _url = new() { ReadOnly = true, Width = 300, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(3, 3, 3, 3) };
    private readonly Label _state = new() { AutoSize = true, MaximumSize = new Size(380, 0), Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(3, 12, 3, 3) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly List<string> _ips = new();

    public ConnectForm(int httpPort, IReadOnlyList<NetworkInfo.LocalAddress> addresses,
        Func<(SetupProgress.Step, string?)> progress, Func<int> approvedDevices, Func<int> connectedClients)
    {
        _httpPort = httpPort;
        _progress = progress;
        _approvedDevices = approvedDevices;
        _connectedClients = connectedClients;

        Text = "iPad Display — iPad 연결하기";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10f);
        Padding = new Padding(16);

        // Wi-Fi / Ethernet first; link-local (169.254, USB-C direct cable) last.
        foreach (var a in addresses.OrderBy(a => a.Address.ToString().StartsWith("169.254.") ? 1 : 0))
        {
            _ips.Add(a.Address.ToString());
            _address.Items.Add($"{a.Address}  ({a.InterfaceName})");
        }
        if (_ips.Count == 0) { _ips.Add("127.0.0.1"); _address.Items.Add("네트워크 연결 없음"); }
        _address.SelectedIndexChanged += (_, _) => UpdateQr();

        var steps = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(380, 0),
            Text = "1. iPad의 카메라로 QR 코드를 찍고, 뜨는 링크를 누르세요 (Safari에서 열림).\n\n" +
                   "2. 페이지 안내대로 인증서를 설치하고 신뢰를 켭니다. 다 되면 페이지가 알아서 다음 단계로 넘어갑니다.\n\n" +
                   "3. 디스플레이를 열어 홈 화면에 추가하고, 홈 화면의 iPad Display 앱을 엽니다.\n\n" +
                   "4. 이 PC에 \"새 iPad 연결 요청\" 창이 뜨면 코드를 확인하고 허용을 누르세요.",
            Margin = new Padding(3, 0, 3, 8),
        };
        var copy = new Button { Text = "복사", AutoSize = true, Margin = new Padding(3, 2, 3, 3) };
        copy.Click += (_, _) => { try { Clipboard.SetText(_url.Text); } catch { } };
        var urlRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        urlRow.Controls.Add(_url);
        urlRow.Controls.Add(copy);

        var right = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Margin = new Padding(0) };
        right.Controls.Add(steps);
        if (_ips.Count > 1)
        {
            right.Controls.Add(new Label { Text = "iPad와 같은 네트워크의 주소를 고르세요:", AutoSize = true, Margin = new Padding(3, 6, 3, 0) });
            right.Controls.Add(_address);
        }
        right.Controls.Add(new Label { Text = "카메라가 안 되면 iPad Safari에 이 주소를 입력하세요:", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 8, 3, 0) });
        right.Controls.Add(urlRow);
        right.Controls.Add(_state);

        var body = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Margin = new Padding(0) };
        body.Controls.Add(_qr, 0, 0);
        body.Controls.Add(right, 1, 0);

        var close = new Button { Text = "닫기", AutoSize = true, MinimumSize = new Size(90, 30), DialogResult = DialogResult.Cancel };
        close.Click += (_, _) => Close();
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.Add(close);

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        root.Controls.Add(body);
        root.Controls.Add(buttons);
        Controls.Add(root);
        CancelButton = close;

        _address.SelectedIndex = 0;
        UpdateQr();
        _timer.Tick += (_, _) => UpdateState();
        UpdateState();
        _timer.Start();
    }

    private string SetupUrl => $"http://{_ips[Math.Max(0, _address.SelectedIndex)]}:{_httpPort}/setup";

    private void UpdateQr()
    {
        _url.Text = SetupUrl;
        var old = _qr.Image;
        using (var ms = new MemoryStream(SetupProgress.QrPng(SetupUrl)))
            _qr.Image = new Bitmap(Image.FromStream(ms));
        old?.Dispose();
    }

    private void UpdateState()
    {
        var (step, address) = _progress();
        var at = address != null ? $" ({address})" : "";
        if (_connectedClients() > 0 && _approvedDevices() > 0)
        {
            _state.ForeColor = Color.ForestGreen;
            _state.Text = "✓ iPad가 연결되었습니다. 이 창을 닫아도 됩니다.";
            return;
        }
        (_state.ForeColor, _state.Text) = step switch
        {
            SetupProgress.Step.DisplayOpened => (Color.DarkOrange, $"iPad가 디스플레이를 열었습니다{at}. 허용 창이 뜨면 허용을 누르세요."),
            SetupProgress.Step.CertificateTrusted => (Color.DarkOrange, $"인증서 설치 완료{at}. 이제 iPad에서 디스플레이를 여세요."),
            SetupProgress.Step.SetupPageOpened => (Color.DarkOrange, $"iPad가 설정 페이지를 열었습니다{at}. 인증서를 설치하고 신뢰를 켜세요."),
            _ => (SystemColors.GrayText, "iPad를 기다리는 중…"),
        };
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        _qr.Image?.Dispose();
        base.OnFormClosed(e);
    }
}
