using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace VelvetCast;

public partial class TrayMenu : Window
{
    private readonly Action<Settings> change;
    private readonly Button power, images, browser, language, applicationId, browserSetup, help, exit;
    private readonly ImageSource musicIcon = MenuIcon("radio");
    private readonly ImageSource videoIcon = MenuIcon("video");
    private Settings current = new();
    private bool russian => current.Russian;

    internal TrayMenu(Action<Settings> change, Action registerBrowser, Action close)
    {
        InitializeComponent();
        this.change = change;
        power = Action("power", () => change(current with { Enabled = !current.Enabled }));
        images = Action("image", () => change(current with { Artwork = !current.Artwork }));
        browser = Action("globe", () => change(current with { Browser = !current.Browser }));
        language = Action("languages", () => change(current with { Russian = !russian }));
        applicationId = Action("key-round", EditId);
        browserSetup = Action("link", registerBrowser);
        help = Action("circle-question-mark", () => OpenTarget("https://github.com/popov777stv-cpu/velvetcast#запуск"));
        exit = Action("x", close);
        Deactivated += (_, _) => { IdEditor.Visibility = Visibility.Collapsed; Hide(); };
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) Hide(); };
        IdInput.KeyDown += (_, args) => { if (args.Key == Key.Enter) SaveApplicationId(this, args); };
    }

    internal void Open()
    {
        var cursor = Forms.Cursor.Position;
        Opacity = 0;
        Show();
        UpdateLayout();
        var source = (HwndSource)PresentationSource.FromVisual(this);
        var scale = source.CompositionTarget.TransformToDevice;
        var bounds = Forms.Screen.FromPoint(cursor).WorkingArea;
        int width = (int)Math.Ceiling(ActualWidth * scale.M11);
        int height = (int)Math.Ceiling(ActualHeight * scale.M22);
        int x = Math.Clamp(cursor.X - width + 14, bounds.Left, Math.Max(bounds.Left, bounds.Right - width));
        int y = Math.Clamp(cursor.Y - height, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - height));
        SetWindowPos(source.Handle, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004);
        Opacity = 1;
        Activate();
        Keyboard.Focus(power);
    }

    internal void Update(Settings settings, NowPlaying? media, DiscordConnection connection, string? notice)
    {
        current = settings;
        Connection.Text = !current.Enabled ? T("Статус выключен", "Sharing off")
            : !Settings.ValidId(current.DiscordId) ? T("Требуется Discord Application ID", "Discord Application ID needed")
            : connection switch
            {
                DiscordConnection.Connected => T("Подключено к Discord", "Connected to Discord"),
                DiscordConnection.AppRejected => T("Discord отклонил активность", "Discord rejected the activity"),
                DiscordConnection.AccessDenied => T("Windows не дала доступ к Discord", "Windows denied access to Discord"),
                _ => T("Ожидание Discord Desktop…", "Waiting for Discord desktop…")
            };
        MediaTitle.Text = media?.Title ?? T("Нет активного медиа", "Nothing playing");
        Cover.Source = settings.Artwork ? (ImageSource?)media?.LocalArtwork ?? (media?.Video == true ? videoIcon : musicIcon)
            : media?.Video == true ? videoIcon : musicIcon;
        if (media is not null)
        {
            var clock = Time(media.Position);
            if (media.Duration > 0) clock += " / " + Time(media.Duration);
            MediaLine.Text = string.Join(" · ", new[] {
                string.IsNullOrWhiteSpace(media.Artist) ? media.Source : media.Artist, clock });
            Position.Visibility = media.Duration > 0 ? Visibility.Visible : Visibility.Collapsed;
            Position.Maximum = Math.Max(1, media.Duration);
            Position.Value = media.Position;
        }
        else
        {
            MediaLine.Text = T("Windows и браузер", "Windows and browser");
            Position.Visibility = Visibility.Collapsed;
        }
        Label(power, T("Показывать в Discord", "Share to Discord"), OnOff(settings.Enabled));
        Label(images, T("Обложки и превью", "Artwork and previews"), OnOff(settings.Artwork));
        Label(browser, T("Медиа из браузера", "Browser media"), OnOff(settings.Browser));
        Label(language, T("Язык", "Language"), russian ? "Русский" : "English");
        applicationId.Visibility = Settings.BundledId is null ? Visibility.Visible : Visibility.Collapsed;
        Label(applicationId, "Discord Application ID", Settings.ValidId(settings.ApplicationId) ? "✓" : "");
        Label(browserSetup, T("Подключить расширение", "Connect browser extension"));
        Label(help, T("Инструкция", "Setup guide"));
        Label(exit, T("Закрыть VelvetCast", "Quit VelvetCast"));
        IdHint.Text = T("Скопируйте Application ID из Discord Developer Portal.",
            "Copy the Application ID from the Discord Developer Portal.");
        SaveId.Content = T("Сохранить", "Save");
        Portal.Content = T("Открыть портал", "Open portal");
        ShowNotice(notice);
    }

    private string T(string ru, string en) => russian ? ru : en;
    private string OnOff(bool enabled) => enabled ? T("Вкл", "On") : T("Выкл", "Off");
    private static string Time(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Clamp(double.IsFinite(seconds) ? seconds : 0, 0, 31_536_000));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    private Button Action(string icon, Action action)
    {
        var button = new Button { Style = (Style)FindResource("Row") };
        var row = new DockPanel();
        var image = new Image { Source = MenuIcon(icon), Width = 16, Height = 16, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(image, Dock.Left);
        row.Children.Add(image);
        var value = new TextBlock { Foreground = (Brush)FindResource("Mint"), FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(value, Dock.Right);
        row.Children.Add(value);
        row.Children.Add(new TextBlock { VerticalAlignment = VerticalAlignment.Center });
        button.Content = row;
        button.Click += (_, _) => action();
        Actions.Children.Add(button);
        return button;
    }

    private static ImageSource MenuIcon(string name) =>
        new BitmapImage(new Uri($"pack://application:,,,/VelvetCast;component/menu/{name}.png"));

    private static void Label(Button button, string label, string value = "")
    {
        var row = (DockPanel)button.Content;
        ((TextBlock)row.Children[1]).Text = value;
        ((TextBlock)row.Children[2]).Text = label;
        System.Windows.Automation.AutomationProperties.SetName(button, $"{label} {value}".Trim());
    }

    private void ShowNotice(string? message)
    {
        Notice.Text = message;
        Notice.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EditId()
    {
        if (IdEditor.Visibility == Visibility.Visible)
        {
            IdEditor.Visibility = Visibility.Collapsed;
            return;
        }
        IdInput.Text = current.ApplicationId;
        IdEditor.Visibility = Visibility.Visible;
        IdInput.Focus();
        IdInput.SelectAll();
    }

    private void SaveApplicationId(object sender, RoutedEventArgs args)
    {
        var id = IdInput.Text.Trim();
        if (id.Length > 0 && !Settings.ValidId(id))
        {
            IdHint.Text = T("Введите числовой Application ID из 17–20 цифр.", "Enter a numeric 17–20 digit Application ID.");
            return;
        }
        IdEditor.Visibility = Visibility.Collapsed;
        change(current with { ApplicationId = id });
    }

    private void OpenPortal(object sender, RoutedEventArgs args) => OpenTarget("https://discord.com/developers/applications");

    internal static void OpenTarget(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
