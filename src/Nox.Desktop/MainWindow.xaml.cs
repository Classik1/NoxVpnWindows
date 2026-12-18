using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nox.Desktop.Presentation;
using Nox.Desktop.Themes;
using Nox.Infrastructure;
using Nox.Domain;
using Nox.Desktop.Controls;

namespace Nox.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel model;
    private bool canClose, closing, exitRequested;
    private readonly bool animations;
    private SystemTray? tray;
    private WindowState restoreState = WindowState.Normal;
    private readonly ReleaseUpdater updater = new();
    private readonly CancellationTokenSource updateLifetime = new();
    private DesktopRelease? update;
    private string releaseRepository = "";
    private bool updating;
    private bool layoutQueued;
    private bool? compactLayout;
    public MainWindow(MainViewModel model, bool animations = true)
    {
        InitializeComponent();
        Resources["ServerCardWidth"] = 302d;
        this.model = model; this.animations = animations; DataContext = model;
        Motion.SetEnabled(this, animations && SystemParameters.ClientAreaAnimation);
        Motion.SetActive(this, false);
        model.Navigated += AnimatePage;
        model.Navigating += PrepareNavigation;
        model.ThemeChanged += mode => ThemeManager.Apply(mode);
        Closing += WindowClosing;
        SourceInitialized += (_, _) => MaxHeight = SystemParameters.WorkArea.Height;
        SizeChanged += (_, _) => QueueLayout();
        IsVisibleChanged += (_, _) => UpdatePresentation();
        SystemParameters.StaticPropertyChanged += SystemSettingsChanged;
        Loaded += (_, _) => tray ??= new SystemTray(model, RestoreFromTray, ExitApplication);
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
            {
                restoreState = WindowState;
                UpdatePresentation();
                return;
            }
            if (tray is null || closing) return;
            Hide();
            tray.OnHidden();
        };
        Closed += (_, _) =>
        {
            updateLifetime.Cancel(); updater.Dispose();
            SystemParameters.StaticPropertyChanged -= SystemSettingsChanged;
            model.Navigated -= AnimatePage;
            model.Navigating -= PrepareNavigation;
            tray?.Dispose(); tray = null;
        };
    }
    private void SystemSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.InvokeAsync(() => Motion.SetEnabled(this, animations && SystemParameters.ClientAreaAnimation));
    }
    private void UpdatePresentation()
    {
        var active = IsVisible && WindowState != WindowState.Minimized;
        Motion.SetActive(this, active);
        model.SetPresentationActive(active);
        if (!active)
        {
            PageHost.BeginAnimation(OpacityProperty, null); PageHost.Opacity = 1;
            PageOffset.BeginAnimation(TranslateTransform.XProperty, null); PageOffset.X = 0;
        }
    }
    private void QueueLayout()
    {
        if (layoutQueued) return;
        layoutQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            layoutQueued = false;
            if (!canClose) AdaptLayout();
        }));
    }
    public async Task CheckAutomaticUpdateAsync()
    {
        if (model.StoredSettings.AutomaticUpdates)
            await CheckUpdateAsync(model.StoredSettings.UpdateRepository, true);
    }
    private async void CheckUpdateClick(object sender, RoutedEventArgs e) =>
        await CheckUpdateAsync(model.UpdateRepository.Trim(), false);

    private async Task CheckUpdateAsync(string repository, bool automatic)
    {
        if (updating || closing) return;
        updating = true;
        CheckUpdateButton.IsEnabled = InstallUpdateButton.IsEnabled = false;
        UpdateStatus.Text = "Проверка GitHub Releases…";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var installed = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
            update = await updater.CheckAsync(repository, installed, timeout.Token);
            releaseRepository = repository;
            UpdateStatus.Text = update is null ? $"Установлена {installed.ToString(3)}. Новых Windows-релизов нет."
                : $"Доступна {update.Version} · {repository} · {update.Size / 1024 / 1024} МБ";
            if (automatic && update is not null) model.ShowNotice($"Доступна NOX {update.Version}. Установка в настройках.");
        }
        catch (OperationCanceledException) { UpdateStatus.Text = "Проверка отменена или истекло время ожидания."; }
        catch { UpdateStatus.Text = "Не удалось проверить обновления. Проверьте репозиторий и соединение."; update = null; }
        finally
        {
            updating = false;
            CheckUpdateButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = update is not null;
        }
    }

    private async void InstallUpdateClick(object sender, RoutedEventArgs e)
    {
        if (updating || update is null || closing) return;
        if (model.Busy)
        {
            UpdateStatus.Text = "Сначала отключите VPN, затем повторите установку.";
            return;
        }
        if (MessageBox.Show(this, $"Скачать NOX {update.Version} из {releaseRepository} и перезапустить приложение?\n\n" +
            "Прежняя папка приложения останется рядом как резервная копия.",
            "NOX / Обновление", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        updating = true;
        CheckUpdateButton.IsEnabled = InstallUpdateButton.IsEnabled = false;
        UpdateStatus.Text = "Загрузка и проверка архива…";
        try
        {
            var payload = await updater.StageAsync(update, updateLifetime.Token);
            if (model.Busy) throw new NoxException("VPN был запущен. Отключите его и повторите установку.");
            UpdateInstaller.Start(payload);
            UpdateStatus.Text = "Перезапуск для установки…";
            ExitApplication();
        }
        catch (OperationCanceledException) { UpdateStatus.Text = "Загрузка отменена."; }
        catch (Exception error)
        {
            UpdateStatus.Text = error is NoxException ? error.Message :
                "Не удалось подготовить обновление. Приложение не изменено.";
        }
        finally
        {
            updating = false;
            CheckUpdateButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = update is not null;
        }
    }
    private void AdaptLayout()
    {
        var compact = ActualWidth < 1120;
        if (compactLayout != compact)
        {
            compactLayout = compact;
            ConnectionDetails.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            DetailsColumn.Width = new GridLength(compact ? 0 : 232);
            ConnectionGap.Width = new GridLength(compact ? 0 : 26);
            ThemeChoices.Columns = compact ? 2 : 4;
        }
        var available = Math.Max(280, ActualWidth - 270);
        var columns = Math.Max(1, (int)(available / 300));
        var width = Math.Round(Math.Max(250, (available - columns * 14) / columns), 1);
        if (Math.Abs((double)Resources["ServerCardWidth"] - width) > .5) Resources["ServerCardWidth"] = width;
        AlignNavigation(false);
    }
    private void PrepareNavigation()
    {
        foreach (var combo in VisualChildren<System.Windows.Controls.ComboBox>(PageHost)) combo.IsDropDownOpen = false;
        if (Keyboard.FocusedElement is DependencyObject focused && PageHost.IsAncestorOf(focused))
            Keyboard.ClearFocus();
    }
    private static IEnumerable<T> VisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T value) yield return value;
            foreach (var descendant in VisualChildren<T>(child)) yield return descendant;
        }
    }
    private void AlignNavigation(bool animate)
    {
        var button = VisualChildren<System.Windows.Controls.Button>(NavigationHost)
            .FirstOrDefault(b => b.CommandParameter?.ToString() == model.CurrentPage.ToString());
        if (button is null || button.ActualHeight <= 0) return;
        var y = button.TranslatePoint(new Point(), NavigationHost).Y;
        NavIndicator.Height = button.ActualHeight;
        Motion.To(NavPosition, TranslateTransform.YProperty, y, 180, animate);
    }
    private void AnimatePage()
    {
        // No synchronous bitmap capture, stale page overlay or queued dispatcher callbacks.
        // SnapshotAndReplace makes rapid navigation replace, rather than accumulate, clocks.
        var animate = animations && Motion.Allowed(this);
        AlignNavigation(animate);
        PageHost.BeginAnimation(OpacityProperty, null); PageHost.Opacity = 1;
        PageOffset.BeginAnimation(TranslateTransform.XProperty, null); PageOffset.X = 0;
        if (!animate) return;
        PageHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(.97, 1, TimeSpan.FromMilliseconds(120)) { FillBehavior = FillBehavior.Stop });
    }
    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (canClose) return;
        e.Cancel = true;
        if (closing) return;
        if (!exitRequested && tray is not null)
        {
            Hide();
            tray.OnHidden();
            return;
        }
        closing = true;
        IsEnabled = false;
        try { await model.DisposeAsync(); }
        catch
        {
            closing = false;
            exitRequested = false;
            IsEnabled = true;
            RestoreFromTray();
            MessageBox.Show(this, "Не удалось подтвердить остановку VPN. Приложение останется открытым. Повторите отключение или выход.",
                "NOX / Завершение", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        canClose = true;
        // Dispose may complete synchronously while WPF is still inside Closing.
        // Reentering Close there throws VerifyNotClosing; always defer to the next turn.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Close));
    }
    public void RestoreFromTray()
    {
        if (canClose) return;
        Show();
        WindowState = restoreState;
        UpdatePresentation();
        Activate();
    }
    public void ExitApplication()
    {
        exitRequested = true;
        Close();
    }
    private void TitleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else DragMove();
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void ExitClick(object sender, RoutedEventArgs e) => ExitApplication();
}
