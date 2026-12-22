using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;
using WinRT.Interop;

namespace HongChuangLink.App;

/// <summary>
/// 同步 Win32 / WinUI 3 原生窗口标题栏与 DWM 非客户区边框的深浅色主题。
/// </summary>
internal static class WindowTitleBarThemeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    public static void Apply(Window window, bool isDark, Color? customDarkBackground = null)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd != IntPtr.Zero)
            {
                var useDark = isDark ? 1 : 0;
                var hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
                if (hr != 0)
                {
                    _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref useDark, sizeof(int));
                }
            }
        }
        catch (Exception)
        {
            // 受限桌面会话不支持 DWM 扩展属性时继续应用 AppWindowTitleBar 配色。
        }

        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported())
            {
                return;
            }

            var titleBar = window.AppWindow.TitleBar;
            if (isDark)
            {
                var bg = customDarkBackground ?? Color.FromArgb(0xFF, 0x20, 0x20, 0x20);
                var inactiveBg = customDarkBackground.HasValue
                    ? Color.FromArgb(0xFF, 0x10, 0x14, 0x1C)
                    : Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A);
                var fg = Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9);
                var inactiveFg = Color.FromArgb(0xFF, 0x8E, 0x96, 0xA4);

                titleBar.BackgroundColor = bg;
                titleBar.InactiveBackgroundColor = inactiveBg;
                titleBar.ForegroundColor = fg;
                titleBar.InactiveForegroundColor = inactiveFg;

                titleBar.ButtonBackgroundColor = bg;
                titleBar.ButtonInactiveBackgroundColor = inactiveBg;
                titleBar.ButtonForegroundColor = fg;
                titleBar.ButtonInactiveForegroundColor = inactiveFg;
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0xFF, 0x35, 0x3A, 0x45);
                titleBar.ButtonHoverForegroundColor = Colors.White;
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0xFF, 0x45, 0x4C, 0x59);
                titleBar.ButtonPressedForegroundColor = Colors.White;
            }
            else
            {
                var bg = Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3);
                var inactiveBg = Color.FromArgb(0xFF, 0xEB, 0xED, 0xF0);
                var fg = Color.FromArgb(0xFF, 0x18, 0x24, 0x31);
                var inactiveFg = Color.FromArgb(0xFF, 0x6E, 0x77, 0x85);

                titleBar.BackgroundColor = bg;
                titleBar.InactiveBackgroundColor = inactiveBg;
                titleBar.ForegroundColor = fg;
                titleBar.InactiveForegroundColor = inactiveFg;

                titleBar.ButtonBackgroundColor = bg;
                titleBar.ButtonInactiveBackgroundColor = inactiveBg;
                titleBar.ButtonForegroundColor = fg;
                titleBar.ButtonInactiveForegroundColor = inactiveFg;
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0xFF, 0xE2, 0xE5, 0xEC);
                titleBar.ButtonHoverForegroundColor = Colors.Black;
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0xFF, 0xD2, 0xD7, 0xE0);
                titleBar.ButtonPressedForegroundColor = Colors.Black;
            }
        }
        catch (Exception)
        {
        }
    }
}
