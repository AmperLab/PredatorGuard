using System;
using PredatorGuard.Shared;

namespace PredatorGuard.UI.Services;

/// <summary>Значок в трее. WinForms-типы указаны полностью, чтобы не конфликтовать с WPF.</summary>
public sealed class TrayService : IDisposable
{
    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action<bool>? WidgetToggled;
    public event Action<string>? ProfileRequested;

    private readonly System.Windows.Forms.NotifyIcon _icon;
    private readonly System.Windows.Forms.ToolStripMenuItem _widgetItem;
    private readonly System.Windows.Forms.ToolStripMenuItem _turboItem;
    private bool _suppress;

    public TrayService()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();

        var open = new System.Windows.Forms.ToolStripMenuItem("Открыть");
        open.Click += (_, _) => OpenRequested?.Invoke();
        menu.Items.Add(open);

        _widgetItem = new System.Windows.Forms.ToolStripMenuItem("Виджет") { CheckOnClick = true };
        _widgetItem.CheckedChanged += (_, _) => { if (!_suppress) WidgetToggled?.Invoke(_widgetItem.Checked); };
        menu.Items.Add(_widgetItem);

        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

        _turboItem = new System.Windows.Forms.ToolStripMenuItem(ProfileNames.Title("Turbo"));
        foreach (string name in ProfileNames.All)
        {
            string captured = name;
            var item = name == "Turbo" ? _turboItem : new System.Windows.Forms.ToolStripMenuItem(ProfileNames.Title(name));
            item.Click += (_, _) => ProfileRequested?.Invoke(captured);
            menu.Items.Add(item);
        }
        _turboItem.Visible = false;

        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

        var exit = new System.Windows.Forms.ToolStripMenuItem("Выход");
        exit.Click += (_, _) => ExitRequested?.Invoke();
        menu.Items.Add(exit);

        _icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = CreateIcon(),
            Text = "PredatorGuard",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left)
                OpenRequested?.Invoke();
        };
    }

    public void SetWidgetChecked(bool value)
    {
        _suppress = true;
        _widgetItem.Checked = value;
        _suppress = false;
    }

    public void SetTurboVisible(bool value) => _turboItem.Visible = value;

    public void SetTooltip(string text) => _icon.Text = text.Length > 60 ? text[..60] : text;

    // значок берётся из самого exe (app.ico задан в csproj)
    private static System.Drawing.Icon CreateIcon() =>
        System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application;

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
