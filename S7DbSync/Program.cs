using System;
using System.Windows.Forms;
using S7DbSync.UI;

namespace S7DbSync;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        // Default to Dark Mode with clean, non-gimmicky AntdUI defaults
        AntdUI.Config.IsDark = true;
        AntdUI.Config.Animation = false;
        AntdUI.Config.ShadowEnabled = false;
        AntdUI.Config.TextRenderingHighQuality = true;

        Application.Run(new MainForm());
    }
}
