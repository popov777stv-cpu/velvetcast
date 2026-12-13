using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace VelvetCast;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == BrowserBridge.Origin)
        {
            BrowserBridge.RunHostAsync().GetAwaiter().GetResult();
            return;
        }
        using var singleInstance = new Mutex(true, @"Local\VelvetCast.0f8ad472", out bool first);
        if (!first) return;
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var tray = new TrayApplication(application);
        application.Run();
    }
}

internal sealed class TrayApplication : IDisposable
{
    private readonly Application application;
    private readonly Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon? artworkIcon;
    private readonly BrowserMediaStore browser = new();
    private readonly WindowsMedia windows = new();
    private readonly Discord discord = new();
    private readonly CancellationTokenSource stop = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SemaphoreSlim update = new(1, 1);
    private TrayMenu? menu;
    private NowPlaying? media;
    private string? notice;
    private Settings settings = Settings.Load();

    public TrayApplication(Application application)
    {
        this.application = application;
        var iconResource = Application.GetResourceStream(new Uri(
            "pack://application:,,,/VelvetCast;component/app.ico"));
        if (iconResource is not null)
        {
            using var source = iconResource.Stream;
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            buffer.Position = 0;
            int size = GetSystemMetricsForDpi(49, GetDpiForSystem());
            using var native = new System.Drawing.Icon(buffer, size, size);
            artworkIcon = (System.Drawing.Icon)native.Clone();
        }
        icon = new Forms.NotifyIcon { Icon = artworkIcon ?? System.Drawing.SystemIcons.Application,
            Text = "VelvetCast", Visible = true };
        icon.MouseClick += (_, click) =>
        {
            if (click.Button is Forms.MouseButtons.Left or Forms.MouseButtons.Right) ShowMenu();
        };
        timer.Tick += async (_, _) => await RefreshAsync();
        timer.Start();
        _ = BrowserBridge.ListenAsync(browser, stop.Token);
        _ = RefreshAsync();
    }

    private void ShowMenu()
    {
        if (menu?.IsVisible == true) return;
        menu ??= new TrayMenu(Change, RegisterBrowser, () => _ = ExitAsync());
        menu.Update(settings, media, discord.Connection, notice);
        menu.Open();
    }

    private void Change(Settings newSettings)
    {
        settings = newSettings;
        notice = null;
        try { settings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notice = settings.Russian ? "Не удалось сохранить настройки" : "Couldn't save settings";
        }
        menu?.Update(settings, settings.Enabled ? media : null, discord.Connection, notice);
        _ = RefreshAsync();
    }

    private void RegisterBrowser()
    {
        try
        {
            BrowserBridge.Register();
            string path = Path.Combine(AppContext.BaseDirectory, "browser");
            if (Directory.Exists(path)) TrayMenu.OpenTarget(path);
            notice = settings.Russian ? "Добавьте папку browser в расширениях браузера" :
                "Load the browser folder in your browser's extensions page";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            notice = settings.Russian ? "Не удалось подключить расширение" : "Couldn't register the extension";
        }
        menu?.Update(settings, media, discord.Connection, notice);
    }

    private async Task RefreshAsync()
    {
        if (!await update.WaitAsync(0)) return;
        try
        {
            var snapshot = settings;
            var item = snapshot.Enabled
                ? (snapshot.Browser ? browser.Get() : null) ?? await windows.GetAsync(snapshot.Browser, snapshot.Artwork)
                : null;
            if (snapshot != settings) return;
            media = item;
            await discord.UpdateAsync(snapshot.Enabled ? snapshot.DiscordId : "", item, snapshot.Artwork);
            menu?.Update(settings, settings.Enabled ? media : null, discord.Connection, notice);
        }
        finally { update.Release(); }
    }

    private async Task ExitAsync()
    {
        timer.Stop();
        stop.Cancel();
        await update.WaitAsync();
        try { await discord.CloseAsync(); }
        finally { update.Release(); }
        application.Shutdown();
    }

    public void Dispose()
    {
        stop.Cancel();
        stop.Dispose();
        discord.Dispose();
        icon.Visible = false;
        icon.Dispose();
        artworkIcon?.Dispose();
        update.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
