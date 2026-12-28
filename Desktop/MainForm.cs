using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace StreamerHub;

internal sealed class MainForm : Form
{
    private readonly string _url;
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };

    public MainForm(string url)
    {
        _url = url;
        Text = "StreamerHub - Live Dashboard";
        Width = 1380;
        Height = 860;
        MinimumSize = new Size(980, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(10, 10, 12);
        ForeColor = Color.FromArgb(231, 228, 236);
        Icon = LoadIcon();
        RestorePlacement();

        Controls.Add(_webView);
        HandleCreated += (_, _) => ApplyDarkTitleBar();
        Load += async (_, _) => await InitializeWebViewAsync();
        FormClosing += (_, _) => SavePlacement();
    }

    private void RestorePlacement()
    {
        var p = WindowPlacement.Load();
        if (p == null) return;

        var bounds = new Rectangle(
            p.Left,
            p.Top,
            Math.Max(p.Width, MinimumSize.Width),
            Math.Max(p.Height, MinimumSize.Height));

        // A monitor may be gone since the last run: center the saved size on
        // the primary screen instead of restoring to nowhere.
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds)))
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
            bounds.Width = Math.Min(bounds.Width, area.Width);
            bounds.Height = Math.Min(bounds.Height, area.Height);
            bounds.X = area.X + (area.Width - bounds.Width) / 2;
            bounds.Y = area.Y + (area.Height - bounds.Height) / 2;
        }

        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        if (p.Maximized) WindowState = FormWindowState.Maximized;
    }

    private void SavePlacement()
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        WindowPlacement.Save(bounds, WindowState == FormWindowState.Maximized);
    }

    private static Icon? LoadIcon()
    {
        try
        {
            var path = Path.Combine(AppPaths.BaseDir, "Assets", "app.ico");
            if (File.Exists(path)) return new Icon(path);
        }
        catch { }
        return null;
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamerHub", "WebView2");
            Directory.CreateDirectory(dataDir);
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--disable-breakpad --disable-background-networking " +
                    "--disable-extensions --disable-component-update --no-first-run",
            };
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: dataDir, options: options);
            await _webView.EnsureCoreWebView2Async(env);
            _webView.DefaultBackgroundColor = BackColor;
            _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _webView.CoreWebView2.Settings.AreDevToolsEnabled = Debugger.IsAttached;
            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
            _webView.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess)
                    Log.Warn($"webview nav failed: {e.WebErrorStatus} http://127.0.0.1:{new Uri(_url).Port}/");
            };
            _webView.CoreWebView2.NewWindowRequested += (_, e) =>
            {
                var uri = e.Uri;
                if (string.IsNullOrWhiteSpace(uri)) return;
                if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    e.Handled = true;
                    try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
                }
            };
            _webView.CoreWebView2.NavigationStarting += (_, e) =>
            {
                var uri = e.Uri;
                if (string.IsNullOrWhiteSpace(uri)) return;
                if (uri.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("https://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
                    return;
                if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
                }
            };
            _webView.Source = new Uri(_url);
        }
        catch (Exception ex)
        {
            Log.Error("webview init: " + ex);
            MessageBox.Show(
                this,
                "Failed to initialize WebView2.\n\n" + ex.Message,
                "StreamerHub",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Close();
        }
    }

    private void ApplyDarkTitleBar()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;

        var useDarkMode = 1;
        _ = DwmSetWindowAttribute(Handle, DwmWindowAttribute.UseImmersiveDarkMode, ref useDarkMode, sizeof(int));
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985))
            _ = DwmSetWindowAttribute(Handle, DwmWindowAttribute.UseImmersiveDarkModeBefore20, ref useDarkMode, sizeof(int));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var color = ColorToColorRef(BackColor);
            _ = DwmSetWindowAttribute(Handle, DwmWindowAttribute.CaptionColor, ref color, sizeof(int));
            _ = DwmSetWindowAttribute(Handle, DwmWindowAttribute.BorderColor, ref color, sizeof(int));
        }
    }

    private static int ColorToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    private enum DwmWindowAttribute
    {
        UseImmersiveDarkModeBefore20 = 19,
        UseImmersiveDarkMode = 20,
        BorderColor = 34,
        CaptionColor = 35,
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, DwmWindowAttribute attribute, ref int pvAttribute, int cbAttribute);
}
