using System.ComponentModel;
using System.Windows;
using Nox.Desktop.Presentation;
using Forms = System.Windows.Forms;

namespace Nox.Desktop;

/// <summary>UI-thread-owned notification icon. Only explicit Exit ends the VPN session.</summary>
internal sealed class SystemTray : IDisposable
{
    private readonly MainViewModel model;
    private readonly Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon image;
    private readonly Forms.ContextMenuStrip menu;
    private readonly Forms.ToolStripMenuItem status, disconnect;
    private bool notified;
    public SystemTray(MainViewModel model, Action restore, Action exit)
    {
        this.model = model;
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/NoxVpn;component/Assets/Nox.ico"))!.Stream;
        image = new System.Drawing.Icon(stream);
        menu = new Forms.ContextMenuStrip();
        status = new Forms.ToolStripMenuItem { Enabled = false };
        menu.Items.Add(status);
        menu.Items.Add("Открыть NOX", null, (_, _) => restore());
        disconnect = new Forms.ToolStripMenuItem("Отключить VPN", null, async (_, _) => await model.DisconnectAsync());
        menu.Items.Add(disconnect);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход — остановить VPN", null, (_, _) => exit());
        icon = new Forms.NotifyIcon { Icon = image, ContextMenuStrip = menu, Text = "NOX VPN", Visible = true };
        icon.DoubleClick += (_, _) => restore();
        model.PropertyChanged += ModelChanged;
        Update();
    }
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.Status) or nameof(MainViewModel.Busy)) Update();
    }
    private void Update()
    {
        status.Text = model.Status;
        icon.Text = "NOX VPN · " + model.Status;
        disconnect.Enabled = model.Busy || model.Phase == Nox.Domain.TunnelPhase.Error;
    }
    public void OnHidden()
    {
        if (notified) return;
        notified = true;
        icon.ShowBalloonTip(3000, "NOX VPN", "Окно скрыто, NOX остаётся в трее. VPN продолжает работать, если подключён. Полное завершение — через «Выход».",
            Forms.ToolTipIcon.Info);
    }
    public void Dispose()
    {
        model.PropertyChanged -= ModelChanged;
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
        image.Dispose();
    }
}
