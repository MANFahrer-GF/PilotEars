using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PilotEars.Ui;

/// <summary>Renders the vector logo (App resource "AppLogo") as window and tray icons.</summary>
internal static class Logo
{
    public static RenderTargetBitmap Render(int size)
    {
        // The logo is authored in a 64×64 coordinate system.
        var drawing = ((DrawingImage)System.Windows.Application.Current.FindResource("AppLogo")).Drawing;
        var visual = new DrawingVisual();
        using (var ctx = visual.RenderOpen())
        {
            ctx.PushTransform(new ScaleTransform(size / 64.0, size / 64.0));
            ctx.DrawDrawing(drawing);
            ctx.Pop();
        }
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        return rtb;
    }

    public static System.Drawing.Icon RenderIcon(int size)
    {
        var rtb = Render(size);
        using var ms = new System.IO.MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        encoder.Save(ms);
        ms.Position = 0;
        using var bmp = new System.Drawing.Bitmap(ms);
        // Icon.FromHandle does not own the HICON: clone it into a self-owned
        // icon and free the native handle, otherwise every call leaks a GDI handle.
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)temp.Clone();
        }
        finally { DestroyIcon(hIcon); }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyIcon(IntPtr hIcon);
}
