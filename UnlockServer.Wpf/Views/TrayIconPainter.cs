using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace UnlockServer.Views
{
    /// <summary>
    /// 绘制电量托盘图标，或把程序图标的主色换成灰色。
    /// </summary>
    internal static class TrayIconPainter
    {
        public const int Size = 32;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        public static Icon Create(string key)
        {
            using (var bitmap = new Bitmap(Size, Size, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                graphics.Clear(Color.Transparent);
                if (key != null && key.StartsWith("idle:", StringComparison.Ordinal))
                    DrawBattery(graphics, PercentOf(key), Color.FromArgb(34, 197, 94), false);
                else if (key != null && key.StartsWith("charge:", StringComparison.Ordinal))
                    DrawBattery(graphics, PercentOf(key), Color.FromArgb(245, 158, 11), true);
                else if (key != null && key.StartsWith("full:", StringComparison.Ordinal))
                    DrawBattery(graphics, PercentOf(key), Color.FromArgb(59, 130, 246), false);
                return OwnIcon(bitmap);
            }
        }

        public static Icon GrayMainColor(Icon source)
        {
            using (var bitmap = new Bitmap(Size, Size, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawIcon(source, new Rectangle(0, 0, Size, Size));
                ReplaceMainColorWithGray(bitmap);
                return OwnIcon(bitmap);
            }
        }

        private static void ReplaceMainColorWithGray(Bitmap bitmap)
        {
            var hueCounts = new int[36];
            for (var y = 0; y < bitmap.Height; y++)
            {
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var color = bitmap.GetPixel(x, y);
                    if (color.A < 128 || color.GetSaturation() < 0.25f) continue;
                    hueCounts[((int)(color.GetHue() / 10f)) % 36]++;
                }
            }

            var best = 0;
            for (var i = 1; i < hueCounts.Length; i++)
            {
                if (hueCounts[i] > hueCounts[best]) best = i;
            }
            if (hueCounts[best] == 0) return;
            var mainHue = best * 10f + 5f;

            for (var y = 0; y < bitmap.Height; y++)
            {
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var color = bitmap.GetPixel(x, y);
                    if (color.A < 128 || color.GetSaturation() < 0.2f) continue;
                    if (HueDistance(color.GetHue(), mainHue) > 28f) continue;
                    var gray = (int)Math.Round(color.GetBrightness() * 255);
                    bitmap.SetPixel(x, y, Color.FromArgb(color.A, gray, gray, gray));
                }
            }
        }

        private static float HueDistance(float left, float right)
        {
            var delta = Math.Abs(left - right);
            return delta > 180f ? 360f - delta : delta;
        }

        private static int PercentOf(string key)
        {
            var split = key.IndexOf(':');
            int percent;
            if (split < 0 || !int.TryParse(key.Substring(split + 1), out percent))
                return 0;
            if (percent < 0) return 0;
            if (percent > 100) return 100;
            return percent;
        }

        private static void DrawBattery(Graphics graphics, int percent, Color fill, bool charging)
        {
            var body = new Rectangle(1, 2, 25, 28);
            using (var outline = new Pen(Color.White, 2f))
            {
                graphics.DrawRectangle(outline, body);
                graphics.DrawRectangle(outline, 27, 10, 3, 12);
            }

            var innerWidth = Math.Max(2, (int)Math.Round(21 * (percent / 100.0)));
            using (var brush = new SolidBrush(fill))
            {
                graphics.FillRectangle(brush, 3, 4, innerWidth, 24);
                if (charging)
                    graphics.FillRectangle(brush, 28, 12, 2, 8);
            }

            if (percent >= 100) return;

            var text = percent.ToString();
            var fontSize = LargestTwoDigitSize(graphics, 21f, 24f);
            using (var textBrush = new SolidBrush(Color.White))
            using (var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            })
            {
                graphics.DrawString(text, font, textBrush, new RectangleF(1, 2, 25, 28), format);
            }
        }

        private static float LargestTwoDigitSize(Graphics graphics, float maxWidth, float maxHeight)
        {
            for (var size = 24f; size >= 10f; size -= 1f)
            {
                using (var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    var measured = graphics.MeasureString("88", font);
                    if (measured.Width <= maxWidth && measured.Height <= maxHeight)
                        return size;
                }
            }
            return 10f;
        }

        private static Icon OwnIcon(Bitmap bitmap)
        {
            var handle = bitmap.GetHicon();
            try
            {
                using (var temporary = Icon.FromHandle(handle))
                    return (Icon)temporary.Clone();
            }
            finally
            {
                DestroyIcon(handle);
            }
        }
    }
}
