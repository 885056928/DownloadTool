using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace DownloadTool.Services;

internal sealed class StartupTrayIcon : IDisposable
{
    public StartupTrayIcon(Stream iconResource, Action openWindow, Action exit)
    {
        using var resourceIcon = new Icon(iconResource);
        // 克隆图标，以便应用加载资源后立刻释放源流。
        _image = (Icon)resourceIcon.Clone();
        _menu = new ContextMenuStrip();
        _icon = new NotifyIcon();
        try
        {
            _menu.Items.Add("打开下载工具", null, (_, _) => openWindow());
            _menu.Items.Add("退出", null, (_, _) => exit());
            _icon.Text = "下载工具";
            _icon.Icon = _image;
            _icon.ContextMenuStrip = _menu;
            _icon.MouseClick += (_, args) =>
            {
                if (args.Button == MouseButtons.Left)
                {
                    openWindow();
                }
            };
            _icon.Visible = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private readonly Icon _image;
    private readonly ContextMenuStrip _menu;
    private readonly NotifyIcon _icon;

    public void Dispose()
    {
        _icon.Dispose();
        _menu.Dispose();
        _image.Dispose();
    }
}
