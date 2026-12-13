using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using CrossPost.Core;

namespace CrossPost.Desktop;

internal sealed class WorkspacePreferences
{
    public string Theme { get; set; } = "Тёмная";
    public string Accent { get; set; } = "#8064F4";
    public int Font { get; set; } = 100;
    public int Zoom { get; set; } = 100;
    public int Density { get; set; } = 1;
    public int Motion { get; set; }
    public int Layout { get; set; }
    public double PreviewWidth { get; set; }
    public double SidebarWidth { get; set; }
    public HashSet<string> Disabled { get; set; } = [];
    public List<string> Order { get; set; } = [];
    public HashSet<string> Pinned { get; set; } = [];
    public HashSet<string> HiddenTags { get; set; } = [];
    public int Threshold { get; set; } = 35;
    public int Sort { get; set; }
    public int Days { get; set; } = 7;
    public Dictionary<string,int> Intervals { get; set; } = [];
    public bool SkipMetered { get; set; } = true;
}

public partial class MainWindow
{
    private static readonly int[] FontSizes = [90, 100, 105, 110, 115, 120, 125, 130, 140, 150, 160, 170, 220];
    private const string PreferencesKey = "workspace-preferences";
    private WorkspacePreferences _prefs = new();
    private bool _settingLook;
    private readonly DispatcherTimer _preferenceTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly SemaphoreSlim _preferenceLock = new(1,1);
    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private bool FullMotion => SystemParameters.ClientAreaAnimation && _prefs.Motion == 0;

    private async Task LoadPreferencesAsync()
    {
        _prefs = await _store.ReadDocumentAsync<WorkspacePreferences>(PreferencesKey) ?? new();
        _prefs.Order = _prefs.Order.Where(Platforms.Contains).Concat(Platforms).Distinct().ToList();
        _preferenceTimer.Tick += async (_, _) => await Guard(FlushPreferencesAsync);
        PreviewKeyDown += WorkspaceKey;
        Threshold.Value = _prefs.Threshold;
        TagSort.SelectedIndex = _prefs.Sort;
        foreach (var name in new[] { "Светлая", "Тёмная", "AMOLED", "Системная" })
            Themes.Children.Add(Chip(name, name, () => { _prefs.Theme = name; ApplyLook(); SavePreferencesSoon(); }));
        foreach (var (name, code) in new[] { ("Фиолетовый","#8064F4"), ("Синий","#2879EA"), ("Бирюзовый","#009A91"), ("Розовый","#D34786") })
        {
            var button = Chip(name, code, () => SetAccent(code));
            button.Background = new SolidColorBrush(Darken(ParseColor(code)));
            button.Foreground = Brushes.White;
            Accents.Children.Add(button);
        }
        InitModules();
        LoadLook();
        InitCatalogs();
    }

    private void SavePreferencesSoon()
    {
        _preferenceTimer.Stop();
        _preferenceTimer.Start();
    }

    private async Task FlushPreferencesAsync()
    {
        _preferenceTimer.Stop();
        await _preferenceLock.WaitAsync();
        try { await _store.SaveDocumentAsync(PreferencesKey, _prefs); }
        finally { _preferenceLock.Release(); }
    }

    private void LoadLook()
    {
        _settingLook = true;
        FontScale.Value = _prefs.Font;
        UiScale.Value = _prefs.Zoom;
        Motion.SelectedIndex = _prefs.Motion;
        Density.SelectedIndex = _prefs.Density;
        Arrangement.SelectedIndex = _prefs.Layout;
        _settingLook = false;
        ApplyLook();
    }

    private void LookChanged(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _settingLook) return;
        _prefs.Font = (int)FontScale.Value;
        _prefs.Zoom = (int)UiScale.Value;
        _prefs.Motion = Motion.SelectedIndex;
        _prefs.Density = Density.SelectedIndex;
        _prefs.Layout = Arrangement.SelectedIndex;
        ApplyLook();
        SavePreferencesSoon();
    }

    private void ResetLook(object sender, RoutedEventArgs e)
    {
        _prefs.Font = _prefs.Zoom = 100;
        _prefs.Density = 1;
        _prefs.Theme = "Тёмная";
        _prefs.Accent = "#8064F4";
        _prefs.PreviewWidth = _prefs.SidebarWidth = 0;
        _prefs.Motion = _prefs.Layout = 0;
        LoadLook();
        SavePreferencesSoon();
    }

    private static Color ParseColor(string code) => (Color)ColorConverter.ConvertFromString(code);
    private static Color Blend(Color color, Color other, double amount) => Color.FromRgb(
        (byte)(color.R * (1 - amount) + other.R * amount), (byte)(color.G * (1 - amount) + other.G * amount),
        (byte)(color.B * (1 - amount) + other.B * amount));
    private static Color Darken(Color color)
    {
        while (Luminance(color) > .18) color = Blend(color, Colors.Black, .08);
        return color;
    }
    private void SetAccent(string code)
    {
        _prefs.Accent = code;
        ApplyLook();
        SavePreferencesSoon();
    }
    private void UseAccent(object sender, RoutedEventArgs e)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(AccentCode.Text, "^#[a-fA-F0-9]{6}$")) SetAccent(AccentCode.Text);
        else StatusLabel.Text = "Цвет в формате #RRGGBB, например #8064F4.";
    }

    private void ApplyLook()
    {
        var light = _prefs.Theme == "Светлая" || _prefs.Theme == "Системная" &&
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 1;
        var black = _prefs.Theme == "AMOLED";
        var resources = Application.Current.Resources;
        void Paint(string key, Color value)
        {
            var brush = new SolidColorBrush(value);
            brush.Freeze();
            resources[key] = brush;
        }
        void Pair(string key, string night, string day) => Paint(key, ParseColor(light ? day : night));
        Pair("CanvasBrush", black ? "#000000" : "#101116", "#F1F3F9");
        Pair("Panel", black ? "#0C0C0D" : "#1B1D26", "#FFFFFF");
        Pair("FieldBrush", black ? "#161618" : "#242733", "#F4F5FA");
        Pair("LineBrush","#3A3E50","#CAD0DE");
        Pair("TextBrush","#EFF0F6","#171A28");
        Pair("MutedBrush","#B4B9CA","#51596D");
        Pair("GoodBrush","#50DDAA","#007B53");
        Pair("SelectedBrush","#35384B","#DFE3F2");
        var accent = ParseColor(_prefs.Accent);
        var ink = Darken(accent);
        var bright = accent;
        while (Luminance(bright) < .49) bright = Blend(bright, Colors.White, .12);
        Paint("AccentBrush", light ? ink : Blend(bright, accent, .45));
        Paint("AccentFillBrush", ink);
        Paint("AccentInkBrush", light ? Darken(Blend(ink, Colors.Black, .18)) : bright);
        AccentCode.Text = _prefs.Accent;
        foreach (Button button in Themes.Children)
        {
            var selected = button.ToolTip.ToString() == _prefs.Theme;
            button.Content = (selected ? "✓  " : "") + button.ToolTip;
            button.SetResourceReference(BackgroundProperty, selected ? "AccentFillBrush" : "FieldBrush");
            button.Foreground = selected ? Brushes.White : (Brush)FindResource("TextBrush");
        }
        FontPercent.Text = $"{_prefs.Font}%";
        UiPercent.Text = $"{_prefs.Zoom}%";
        foreach (var size in FontSizes)
            resources["Type" + size] = size * _prefs.Font / 1000d;
        resources["ButtonHeight"] = (double)(32 + _prefs.Density * 5);
        resources["CompactHeight"] = (double)(26 + _prefs.Density * 3);
        resources["CardPadding"] = new Thickness(14 + _prefs.Density * 5);
        Workspace.LayoutTransform = new ScaleTransform(_prefs.Zoom / 100d, _prefs.Zoom / 100d);
        ResizeWorkspace();
        UpdateResponsiveLayout();
        if (IsLoaded) NativeWindowTheme.Apply(this, !light);
        if (TagsView.Visibility == Visibility.Visible) RenderTags();
    }

    private void FitWorkspace(object sender, SizeChangedEventArgs e) => ResizeWorkspace();
    private void ResizeWorkspace()
    {
        if (Workspace == null || Frame.ActualWidth < 1) return;
        var zoom = Math.Clamp(_prefs.Zoom,80,150) / 100d;
        var font = Math.Max(1, _prefs.Font / 100d);
        var minWidth = 808 * font;
        var minHeight = 576 * font;
        // At extreme magnification retain access to every control via the outer scroll viewer.
        var w = Frame.ActualWidth / zoom;
        var h = Frame.ActualHeight / zoom;
        var overflow = w < minWidth || h < minHeight;
        WorkspaceScroll.HorizontalScrollBarVisibility = WorkspaceScroll.VerticalScrollBarVisibility =
            overflow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        if (overflow) { w -= 20 / zoom; h -= 20 / zoom; }
        Workspace.Width = Math.Max(minWidth, Math.Floor(w));
        Workspace.Height = Math.Max(minHeight, Math.Floor(h));
    }
}
