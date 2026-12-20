using System.ComponentModel;
using System.Windows;
using PhoneCam.Studio.ViewModels;
using Forms = System.Windows.Forms;

namespace PhoneCam.Studio;

/// <summary>Значок в области уведомлений: окно можно спрятать, а камера продолжит работать.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly MainViewModel _model;
    private readonly Action _show;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _vanish, _connection;
    private bool _hintShown;

    public TrayIcon(MainViewModel model, Action show, Action exit)
    {
        _model = model;
        _show = show;
        var open = new Forms.ToolStripMenuItem("Открыть PhoneCam", null, (_, _) => show());
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        _connection = new Forms.ToolStripMenuItem("", null, (_, _) => model.ToggleConnectionCommand.Execute(null));
        _vanish = new Forms.ToolStripMenuItem("", null, (_, _) => model.Vanish.ToggleCommand.Execute(null));
        var menu = new Forms.ContextMenuStrip();
        menu.Items.AddRange([open, _connection, _vanish, new Forms.ToolStripSeparator(), new Forms.ToolStripMenuItem("Выход", null, (_, _) => exit())]);
        menu.Opening += (_, _) =>
        {
            _connection.Text = model.IsActive ? "Отключить телефон" : "Подключить телефон";
            _vanish.Text = model.Vanish.IsHidden ? "Появиться" : "Исчезнуть";
            _vanish.Visible = model.Vanish.IsReady;
        };

        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/phonecam.ico")).Stream;
        _icon = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) show();
        };
        _icon.BalloonTipClicked += (_, _) => show();
        model.PropertyChanged += ModelChanged;
        UpdateText();
    }

    /// <summary>Один раз за запуск объясняет, куда делось окно.</summary>
    public void ExplainHiding()
    {
        if (_hintShown) return;
        _hintShown = true;
        _icon.ShowBalloonTip(4000, "PhoneCam работает в фоне", "Камера доступна программам. Нажмите на значок, чтобы открыть окно.", Forms.ToolTipIcon.Info);
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.StatusText)) UpdateText();
    }

    private void UpdateText()
    {
        var text = "PhoneCam: " + _model.StatusText;
        _icon.Text = text.Length > 63 ? text[..62] + "…" : text; // ограничение Windows
    }

    public void Dispose()
    {
        _model.PropertyChanged -= ModelChanged;
        _icon.Visible = false; // иначе значок висит, пока на него не наведут мышь
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
    }
}
