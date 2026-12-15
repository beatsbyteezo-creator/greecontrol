using System.IO;
using System.Diagnostics;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Text.Json;

namespace GreeControl.Native;

public sealed class Form1 : Window
{
    private const double FallbackOpacity = 0.94;
    private const double CornerRadius = 24;
    private const double SlideDistance = 18;
    private FrostedBackdrop? backdrop;
    private IntPtr panelHandle;
    private bool animating;
    private TimeSpan? firstFrameTime;
    private TimeSpan? lastFrameTime;
    private Rect restingBounds = Rect.Empty;
    private bool panelRequested = true;
    private bool panelReady;
    private bool exitRequested;
    private int entranceRequest;
    private double progress;
    private double transitionStart;
    private double transitionTarget;
    private Action? afterHide;

    private readonly WebView2CompositionControl browser = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(25, 28, 27) };
    private readonly Grid panel = new() { Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(25, 28, 27)), Opacity = 0 };
    private readonly Forms.NotifyIcon trayIcon;
    private Process? bridge;
    private bool reallyExit;
    private bool closed;
    private readonly DispatcherTimer assistantMonitor = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer updateMonitor = new() { Interval = TimeSpan.FromMinutes(15) };
    private bool checkingUpdate;
    private bool webPageReady;
    private string? pendingUpdateNotice;
    private string? pendingUpdateAction;
    private bool pendingUpdatePersistent;

    private async Task QuickAsync(string key)
    {
        if (!webPageReady || browser.CoreWebView2 is null) { RestoreFromTray(); return; }
        try
        {
            await browser.CoreWebView2.ExecuteScriptAsync($"window.greeQuick?.({JsonSerializer.Serialize(key)})");
        }
        catch (InvalidOperationException) { if (!closed) RestoreFromTray(); }
    }

    public Form1()
    {
        Title = "Gree Control";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        PositionAboveClock();

        var iconPath = Path.Combine(AppContext.BaseDirectory, "gree-control.ico");
        var icon = File.Exists(iconPath) ? new System.Drawing.Icon(iconPath) : null;
        var trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("Abrir Gree Control", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        foreach (var (title, key) in new[] { ("Ligar", "on"), ("Desligar", "off"), ("Aumentar 1 °C", "plus"), ("Diminuir 1 °C", "minus"), ("Sono", "sono"), ("Trabalho", "trabalho"), ("Economia", "economia"), ("Relaxar", "relaxar") })
            trayMenu.Items.Add(title, null, async (_, _) => await QuickAsync(key));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("Sair", null, (_, _) => ExitFromTray());
        trayIcon = new Forms.NotifyIcon
        {
            Text = "Gree Control",
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        trayIcon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) RestoreFromTray(); };
        assistantMonitor.Tick += (_, _) =>
        {
            if (webPageReady && browser.CoreWebView2 is not null)
                _ = browser.CoreWebView2.ExecuteScriptAsync("(async()=>{await window.greeActions?.refreshStatus?.();window.greeAssistantBackgroundCheck?.();window.greeAutomationTick?.()})()");
        };
        updateMonitor.Tick += async (_, _) => await CheckForUpdatesAsync();
        panel.Children.Add(browser);
        Content = panel;
        panel.SizeChanged += (_, e) =>
        {
            var radius = Math.Min(CornerRadius, Math.Min(e.NewSize.Width, e.NewSize.Height) / 2);
            panel.Clip = new RectangleGeometry(new Rect(e.NewSize), radius, radius);
        };
        SourceInitialized += (_, _) =>
        {
            panelHandle = new WindowInteropHelper(this).Handle;
            FrostedBackdrop.DisableSystemTransitions(panelHandle);
            backdrop = FrostedBackdrop.TryCreate();
            if (backdrop is null)
                return;

            ParkFrostedPanel();
            panel.Background = System.Windows.Media.Brushes.Transparent;
            panel.Opacity = 1;
            browser.DefaultBackgroundColor = System.Drawing.Color.Transparent;
        };
        Loaded += LoadApp;
        Closed += (_, _) =>
        {
            closed = true;
            webPageReady = false;
            StopPanelAnimation();
            assistantMonitor.Stop();
            updateMonitor.Stop();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            trayMenu.Dispose();
            icon?.Dispose();
            backdrop?.Dispose();
            StopBridge();
            browser.Dispose();
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!reallyExit)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(() =>
            {
                if (!closed && !exitRequested)
                    HideToTray();
            });
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!exitRequested && panelRequested)
            HideToTray();
    }

    private void HideToTray()
    {
        panelRequested = false;
        if (webPageReady && browser.CoreWebView2 is not null)
            _ = browser.CoreWebView2.ExecuteScriptAsync("window.greePanelVisible=false");
        entranceRequest++;
        AnimatePanel(0);
    }

    internal void RestoreFromTray()
    {
        if (closed || exitRequested)
            return;

        panelRequested = true;
        if (webPageReady && browser.CoreWebView2 is not null)
            _ = browser.CoreWebView2.ExecuteScriptAsync("window.greePanelVisible=true;window.dispatchEvent(new Event('gree:view'));window.greeActions?.refreshStatus()");
        PositionAboveClock();
        Show();
        Activate();
        browser.Focus();
        if (panelReady)
            _ = PrepareEntranceAsync();
    }

    private async Task PrepareEntranceAsync()
    {
        var request = ++entranceRequest;
        if (backdrop is not null && progress == 0)
        {
            // Show both surfaces off-screen first: WebView2 can resume and DWM can
            // initialize the acrylic without exposing either surface by itself.
            ParkFrostedPanel();
            panel.Opacity = 1;
            PresentFrostedPanel(SystemParameters.VirtualScreenLeft - Width - 100, restingBounds.Top);
            await Task.Delay(35);
        }

        if (request == entranceRequest && panelRequested && IsVisible && !exitRequested)
            AnimatePanel(1);
    }

    private void ExitFromTray()
    {
        CloseAfterAnimation(() =>
        {
            reallyExit = true;
            Close();
        });
    }

    private void CloseAfterAnimation(Action onHidden)
    {
        if (exitRequested)
            return;

        exitRequested = true;
        afterHide = onHidden;
        HideToTray();
    }

    private void AnimatePanel(double target)
    {
        if (animating && transitionTarget == target)
            return;

        transitionStart = progress;
        transitionTarget = target;
        firstFrameTime = null;
        if (progress != target && SystemParameters.ClientAreaAnimation)
        {
            if (target == 1 && progress == 0 && backdrop is not null)
                PresentFrostedPanel(restingBounds.Left, restingBounds.Top + SlideDistance);
            if (!animating)
            {
                animating = true;
                CompositionTarget.Rendering += AdvanceAnimation;
            }
            return;
        }

        FinishAnimation();
    }

    private void AdvanceAnimation(object? sender, EventArgs e)
    {
        var frameTime = ((RenderingEventArgs)e).RenderingTime;
        if (frameTime == lastFrameTime)
            return;

        lastFrameTime = frameTime;
        if (firstFrameTime is null)
        {
            firstFrameTime = frameTime;
            return;
        }

        var duration = (transitionTarget == 1 ? 210 : 170) * Math.Abs(transitionTarget - transitionStart);
        var fraction = (frameTime - firstFrameTime.Value).TotalMilliseconds / Math.Max(60, duration);
        if (fraction >= 1)
        {
            FinishAnimation();
            return;
        }

        var eased = transitionTarget == 1
            ? 1 - (1 - fraction) * (1 - fraction)
            : fraction * fraction;
        progress = transitionStart + (transitionTarget - transitionStart) * eased;
        ApplyPanelFrame();
    }

    private void StopPanelAnimation()
    {
        if (!animating)
            return;

        CompositionTarget.Rendering -= AdvanceAnimation;
        animating = false;
        lastFrameTime = null;
    }

    private void FinishAnimation()
    {
        StopPanelAnimation();
        progress = transitionTarget;
        ApplyPanelFrame();
        if (progress != 0)
            return;

        Hide();
        var callback = afterHide;
        afterHide = null;
        callback?.Invoke();
    }

    private void ApplyPanelFrame()
    {
        var top = restingBounds.Top + (1 - progress) * SlideDistance;
        if (backdrop is not null)
        {
            if (progress > 0 && IsVisible)
            {
                PresentFrostedPanel(restingBounds.Left, top);
                return;
            }

            backdrop.Hide();
            ParkFrostedPanel();
            return;
        }

        panel.Opacity = progress * (SystemParameters.HighContrast ? 1 : FallbackOpacity);
        Left = restingBounds.Left;
        Top = top;
    }

    private void ParkFrostedPanel()
    {
        Left = SystemParameters.VirtualScreenLeft - Width - 100;
        Top = restingBounds.Top;
    }

    private void PresentFrostedPanel(double left, double top)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        backdrop?.Present(panelHandle, (int)Math.Round(left * dpi.DpiScaleX),
            (int)Math.Round(top * dpi.DpiScaleY), (int)Math.Round(CornerRadius * 2 * dpi.DpiScaleX),
            Math.Max(2, (int)Math.Round(2 * dpi.DpiScaleX)));
    }

    private void PositionAboveClock()
    {
        var area = SystemParameters.WorkArea;
        const double inset = 8;
        Width = Math.Min(446, Math.Max(1, area.Width - inset * 2));
        Height = Math.Min(760, Math.Max(1, area.Height - inset * 2));
        restingBounds = new Rect(area.Right - Width - inset, area.Bottom - Height - inset, Width, Height);
        ApplyPanelFrame();
    }

    private async void LoadApp(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadApp;
        try
        {
            var root = AppContext.BaseDirectory;
            var nodeExecutable = Path.Combine(root, "node.exe");
            var webViewProfile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GreeControl", "WebView2");
            try { Directory.CreateDirectory(webViewProfile); }
            catch { webViewProfile = Path.Combine(Path.GetTempPath(), "GreeControl", "WebView2"); Directory.CreateDirectory(webViewProfile); }
            browser.CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = webViewProfile };
            bridge = new Process
            {
                StartInfo = new ProcessStartInfo(File.Exists(nodeExecutable) ? nodeExecutable : "node")
                {
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    ArgumentList = { Path.Combine(root, "servidor.cjs"), "--native-parent" }
                },
                EnableRaisingEvents = true
            };
            bridge.Start();
            var readUrl = bridge.StandardOutput.ReadLineAsync();
            var completed = await Task.WhenAny(readUrl, Task.Delay(TimeSpan.FromSeconds(12)));
            if (completed != readUrl) throw new InvalidOperationException("A ponte local demorou para iniciar.");
            var url = await readUrl;
            if (closed || exitRequested)
                return;
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))
                throw new InvalidOperationException("Não foi possível iniciar a ponte local do Gree.");

            // Keep draining both streams so the bridge cannot block on a full pipe.
            bridge.ErrorDataReceived += (_, _) => { };
            bridge.BeginErrorReadLine();
            _ = DrainBridgeOutputAsync(bridge.StandardOutput);

            var origin = JsonSerializer.Serialize(new Uri(url).GetLeftPart(UriPartial.Authority));
            var frosted = backdrop is null ? "false" : "true";
            await browser.EnsureCoreWebView2Async();
            if (closed || exitRequested)
                return;
            await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync($$"""
                if (window === window.top && location.origin === {{origin}}) document.addEventListener('DOMContentLoaded', () => {
                    const root = document.documentElement;
                    root.setAttribute('data-native-panel', '');
                    if ({{frosted}}) root.setAttribute('data-frosted-panel', '');
                }, { once: true });
                """);
            if (closed || exitRequested)
                return;
            browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
            browser.CoreWebView2.PermissionRequested += (_, request) =>
            {
                if (request.PermissionKind != Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind.Geolocation)
                    return;

                var origin = Uri.TryCreate(request.Uri, UriKind.Absolute, out var permissionUri)
                    ? permissionUri
                    : null;
                if (origin is null || (origin.Host != "127.0.0.1" && origin.Host != "localhost"))
                {
                    request.State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState.Deny;
                    return;
                }

                // The app serves only from its own loopback bridge. Grant location there
                // automatically so local weather and Gree Assistente work without a dialog.
                request.State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState.Allow;
            };
            browser.CoreWebView2.WebMessageReceived += (_, message) =>
            {
                var text = message.TryGetWebMessageAsString();
                if (text.StartsWith("quick:", StringComparison.Ordinal))
                {
                    trayIcon.ShowBalloonTip(2500, "Gree Control", text[6..], Forms.ToolTipIcon.Info);
                    return;
                }
                if (text == "hide-panel")
                {
                    HideToTray();
                    return;
                }

                if (text == "install-update")
                {
                    CloseAfterAnimation(() =>
                    {
                        if (ReleaseUpdater.InstallPending(ShowUpdateNotice, () =>
                        {
                            reallyExit = true;
                            Close();
                        }))
                            return;

                        exitRequested = false;
                        RestoreFromTray();
                    });
                    return;
                }
            };
            browser.CoreWebView2.NavigationCompleted += (_, navigation) =>
            {
                if (closed || exitRequested)
                    return;
                if (!panelReady && !navigation.IsSuccess)
                {
                    ReportStartupFailure(new InvalidOperationException(
                        $"Não foi possível carregar o painel do Gree Control ({navigation.WebErrorStatus})."));
                    return;
                }
                if (!panelReady)
                {
                    panelReady = true;
                    if (panelRequested)
                        _ = PrepareEntranceAsync();
                }
                webPageReady = navigation.IsSuccess;
                if (webPageReady && pendingUpdateNotice is not null)
                {
                    var message = pendingUpdateNotice;
                    var action = pendingUpdateAction;
                    var persistent = pendingUpdatePersistent;
                    pendingUpdateNotice = null;
                    pendingUpdateAction = null;
                    ShowUpdateNotice(message, action, persistent);
                }
            };
            browser.CoreWebView2.Navigate(url);
            assistantMonitor.Start();
            updateMonitor.Start();
            _ = CheckForUpdatesAsync();
        }
        catch (Exception ex)
        {
            ReportStartupFailure(ex);
        }
    }

    private void ReportStartupFailure(Exception error)
    {
        if (closed || exitRequested)
            return;

        exitRequested = true;
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "GreeControl-startup.log"), $"{DateTime.Now:O}{Environment.NewLine}{error}{Environment.NewLine}"); } catch { }
        System.Windows.MessageBox.Show(error.Message, "Gree Control", MessageBoxButton.OK, MessageBoxImage.Error);
        reallyExit = true;
        Close();
    }

    private async Task CheckForUpdatesAsync()
    {
        if (checkingUpdate || closed)
            return;

        checkingUpdate = true;
        try
        {
            await ReleaseUpdater.CheckForUpdateAsync((message, action, persistent) =>
            {
                if (!closed)
                    ShowUpdateNotice(message, action, persistent);
            });
        }
        finally
        {
            checkingUpdate = false;
        }
    }

    private void ShowUpdateNotice(string message, string? actionLabel = null, bool persistent = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowUpdateNotice(message, actionLabel, persistent));
            return;
        }
        if (closed)
            return;
        if (!webPageReady || browser.CoreWebView2 is null)
        {
            pendingUpdateNotice = message;
            pendingUpdateAction = actionLabel;
            pendingUpdatePersistent = persistent;
            return;
        }
        var encodedMessage = JsonSerializer.Serialize(message);
        var encodedAction = JsonSerializer.Serialize(actionLabel);
        _ = browser.CoreWebView2.ExecuteScriptAsync($"window.greeUpdateNotice?.({encodedMessage},{encodedAction},{persistent.ToString().ToLowerInvariant()})");
    }

    private static async Task DrainBridgeOutputAsync(StreamReader output)
    {
        try
        {
            while (await output.ReadLineAsync() is not null) { }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private void StopBridge()
    {
        var process = bridge;
        bridge = null;
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        finally { process.Dispose(); }
    }
}
