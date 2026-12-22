using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Achievement icons, resampled once by the imaging codec to the exact size they are drawn at
    /// (in device pixels), so they are not rescaled at render time. Never enlarges an icon.
    /// ConverterParameter = drawn size in DIPs (default 64).
    /// </summary>
    public sealed class SharpIconConverter : IValueConverter
    {
        private static readonly ConcurrentDictionary<string, BitmapSource> Cache = new ConcurrentDictionary<string, BitmapSource>();

        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();

        private static double DpiScale()
        {
            try { uint dpi = GetDpiForSystem(); return dpi >= 96 ? dpi / 96.0 : 1.0; }
            catch { return 1.0; }
        }

        // The overlay is a 1600x900 canvas inside a Viewbox, so icons are drawn at screen pixels / canvas size.
        private static double CanvasScale()
        {
            double dpi = DpiScale();
            double s = Math.Min(System.Windows.SystemParameters.PrimaryScreenWidth * dpi / 1600.0,
                                System.Windows.SystemParameters.PrimaryScreenHeight * dpi / 900.0);
            return s > 0.25 ? s : dpi;
        }

        // Resample to the exact on-screen size, then apply a light unsharp mask.
        private static void Sharpen(BitmapSource source, WriteableBitmap dest)
        {
            int w = dest.PixelWidth, h = dest.PixelHeight, stride = w * 4;
            BitmapSource scaled = new TransformedBitmap(source, new System.Windows.Media.ScaleTransform(
                (double)w / source.PixelWidth, (double)h / source.PixelHeight));
            var bgra = new FormatConvertedBitmap(scaled, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var src = new byte[stride * h];
            bgra.CopyPixels(new System.Windows.Int32Rect(0, 0, Math.Min(w, bgra.PixelWidth), Math.Min(h, bgra.PixelHeight)), src, stride, 0);
            var dst = (byte[])src.Clone();
            const double amount = 0.6;
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                    for (int c = 0; c < 3; c++)
                    {
                        int i = y * stride + x * 4 + c;
                        double blur = (src[i - 4] + src[i + 4] + src[i - stride] + src[i + stride]) / 4.0;
                        double v = src[i] + amount * (src[i] - blur);
                        dst[i] = (byte)Math.Max(0, Math.Min(255, v));
                    }
            dest.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), dst, stride, 0);
        }

        private static WriteableBitmap NewTarget(int size)
        {
            return new WriteableBitmap(size, size, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string path = value as string;
            if (string.IsNullOrWhiteSpace(path)) return null;

            double dips = 64;
            if (parameter != null) double.TryParse(parameter.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out dips);
            int target = (int)Math.Round(dips * CanvasScale());
            string key = path + "|" + target;

            BitmapSource cached;
            if (Cache.TryGetValue(key, out cached)) return cached;

            try
            {
                Uri uri;
                if (!Uri.TryCreate(path, UriKind.RelativeOrAbsolute, out uri)) return path;
                if (!uri.IsAbsoluteUri) uri = new Uri(new Uri("pack://application:,,,/"), uri);

                int sourceWidth = 0;
                if (uri.IsFile)
                {
                    if (!File.Exists(uri.LocalPath)) return path;
                    try
                    {
                        using (var fs = File.OpenRead(uri.LocalPath))
                            sourceWidth = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0].PixelWidth;
                    }
                    catch { }
                }

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = uri;
                bmp.CacheOption = BitmapCacheOption.OnLoad;   // do not keep the file locked
                if (sourceWidth > target * 2) bmp.DecodePixelWidth = target * 2;
                bmp.EndInit();

                var sharp = NewTarget(target);
                if (bmp.IsDownloading)
                {
                    // Web icon: hand back an empty bitmap now and fill it when the download finishes.
                    bmp.DownloadCompleted += (o, e) =>
                    {
                        try { Sharpen(bmp, sharp); Cache[key] = sharp; } catch { }
                    };
                    return sharp;
                }
                Sharpen(bmp, sharp);
                Cache[key] = sharp;
                return sharp;
            }
            catch { return path; }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
