using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Mailgrove.App.Helpers;

/// <summary>
/// Start parameter --capture &lt;file.png&gt;: the app renders its own window content to a PNG (XAML tree through
/// RenderTargetBitmap, WebView2 areas through CapturePreview) and exits. It draws only the app's own content, so no other window or
/// desktop content can end up in the picture, and it also works when no desktop is attached (disconnected session).
/// The title bar and the Mica backdrop are not part of it; the window background is filled with the theme background color.
/// </summary>
/// <summary>The dialog that is open while <see cref="WindowCapture"/> runs (set by the demo start parameter --storage-dialog), or null.</summary>
public static class CaptureOverlay
{
    public static FrameworkElement? Current { get; set; }

    /// <summary>A dialog dims the page behind it (smoke layer); a flyout does not (--adv-search sets this to false).</summary>
    public static bool Dim { get; set; } = true;
}

public static class WindowCapture
{
    /// <param name="outputScale">
    /// Pixel density of the picture (1.0 = 100 %, 1.5 = 150 %); null = the scale of this display. The layout stays the one of the display
    /// (the window is 1400 x 900 device-independent pixels); only the rendering is made at the other density (start parameter --capture-scale).
    /// </param>
    public static async Task SaveAsync(FrameworkElement root, string path, double? outputScale = null)
    {
        var scale = outputScale ?? root.XamlRoot.RasterizationScale;
        var rtb = new RenderTargetBitmap();
        if (outputScale is null) await rtb.RenderAsync(root);
        else await rtb.RenderAsync(root, (int)Math.Round(root.ActualWidth * scale), (int)Math.Round(root.ActualHeight * scale));
        int width = rtb.PixelWidth, height = rtb.PixelHeight;
        var xaml = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await rtb.GetPixelsAsync());                 // BGRA8, premultiplied alpha

        var dark = root.ActualTheme == ElementTheme.Dark;
        byte bgR = dark ? (byte)0x20 : (byte)0xF3, bgG = dark ? (byte)0x20 : (byte)0xF3, bgB = dark ? (byte)0x20 : (byte)0xF3;
        var pixels = new byte[xaml.Length];
        for (var i = 0; i < xaml.Length; i += 4)
        {
            var inv = 255 - xaml[i + 3];                                      // blend premultiplied source over the background
            pixels[i] = (byte)Math.Min(255, xaml[i] + bgB * inv / 255);
            pixels[i + 1] = (byte)Math.Min(255, xaml[i + 1] + bgG * inv / 255);
            pixels[i + 2] = (byte)Math.Min(255, xaml[i + 2] + bgR * inv / 255);
            pixels[i + 3] = 255;
        }

        // An open dialog lives in the popup layer, which the render of the window content does not contain: it is rendered
        // separately and laid over the page (screenshots of dialogs; only the app's own visuals, as before).
        if (CaptureOverlay.Current is { XamlRoot: not null } overlay)
        {
            // The smoke layer of a ContentDialog (black, 30 %) is part of the popup layer too: dim the page as the real dialog does.
            if (CaptureOverlay.Dim) DimForSmokeLayer(pixels);
            var obmp = new RenderTargetBitmap();
            if (outputScale is null) await obmp.RenderAsync(overlay);
            else await obmp.RenderAsync(overlay, (int)Math.Round(overlay.ActualWidth * scale), (int)Math.Round(overlay.ActualHeight * scale));
            var ow = obmp.PixelWidth;
            var oh = obmp.PixelHeight;
            var over = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await obmp.GetPixelsAsync());
            int ox, oy;
            try
            {
                var p = overlay.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
                ox = (int)Math.Round(p.X * scale);
                oy = (int)Math.Round(p.Y * scale);
            }
            catch (Exception) { ox = (width - ow) / 2; oy = (height - oh) / 2; }
            for (var y = 0; y < oh; y++)
                for (var x = 0; x < ow; x++)
                {
                    int tx = ox + x, ty = oy + y;
                    if (tx < 0 || ty < 0 || tx >= width || ty >= height) continue;
                    var s = (y * ow + x) * 4;
                    var d = (ty * width + tx) * 4;
                    var inv = 255 - over[s + 3];
                    pixels[d] = (byte)Math.Min(255, over[s] + pixels[d] * inv / 255);
                    pixels[d + 1] = (byte)Math.Min(255, over[s + 1] + pixels[d + 1] * inv / 255);
                    pixels[d + 2] = (byte)Math.Min(255, over[s + 2] + pixels[d + 2] * inv / 255);
                }
        }

        foreach (var web in Find<WebView2>(root).Where(w => w.CoreWebView2 is not null && w.ActualWidth > 1 && w.ActualHeight > 1))
        {
            var topLeft = web.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
            int x0 = (int)Math.Round(topLeft.X * scale), y0 = (int)Math.Round(topLeft.Y * scale);
            int w = (int)Math.Round(web.ActualWidth * scale), h = (int)Math.Round(web.ActualHeight * scale);
            using var ms = new InMemoryRandomAccessStream();
            await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            ms.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(ms);
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform { ScaledWidth = (uint)w, ScaledHeight = (uint)h }, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var web8 = data.DetachPixelData();
            for (var y = 0; y < h && y0 + y < height; y++)
                for (var x = 0; x < w && x0 + x < width; x++)
                {
                    if (x0 + x < 0 || y0 + y < 0) continue;
                    System.Buffer.BlockCopy(web8, (y * w + x) * 4, pixels, ((y0 + y) * width + x0 + x) * 4, 4);
                }
        }

        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(await EnsureFileAsync(path));
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        stream.Size = 0;
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96 * scale, 96 * scale, pixels);
        await encoder.FlushAsync();
    }

    /// <summary>Standard ContentDialog smoke layer: black at 30 % opacity over the page (BGRA8, alpha stays 255).</summary>
    public const int SmokePercent = 30;

    public static void DimForSmokeLayer(byte[] bgra)
    {
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = (byte)(bgra[i] * (100 - SmokePercent) / 100);
            bgra[i + 1] = (byte)(bgra[i + 1] * (100 - SmokePercent) / 100);
            bgra[i + 2] = (byte)(bgra[i + 2] * (100 - SmokePercent) / 100);
        }
    }

    private static Task<string> EnsureFileAsync(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (!File.Exists(full)) File.WriteAllBytes(full, []);
        return Task.FromResult(full);
    }

    private static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) yield return t;
            foreach (var nested in Find<T>(child)) yield return nested;
        }
    }
}
