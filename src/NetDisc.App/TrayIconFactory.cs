// SPDX-License-Identifier: Apache-2.0

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NetDisc.App;

/// <summary>Tray icon states. The glyph is drawn at runtime, so no binary asset
/// is stored in the repository.</summary>
internal enum TrayIconState
{
    Connected,
    Disconnected,
    Busy,
    Faulted,
}

/// <summary>Creates tray icons with GDI+.</summary>
internal static partial class TrayIconFactory
{
    private static readonly Color ConnectedColor = Color.FromArgb(0x2E, 0x9E, 0x4F);
    private static readonly Color DisconnectedColor = Color.FromArgb(0xC0, 0x39, 0x2B);
    private static readonly Color BusyColor = Color.FromArgb(0xD6, 0x89, 0x10);
    private static readonly Color FaultedColor = Color.FromArgb(0x7F, 0x8C, 0x8D);
    private static readonly Color GlyphColor = Color.White;

    /// <summary>Draws one icon at the requested pixel size.</summary>
    public static Icon Create(TrayIconState state, int size)
    {
        if (size <= 0)
        {
            size = 16;
        }

        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);

            var background = state switch
            {
                TrayIconState.Connected => ConnectedColor,
                TrayIconState.Disconnected => DisconnectedColor,
                TrayIconState.Busy => BusyColor,
                _ => FaultedColor,
            };

            var bounds = new Rectangle(0, 0, size, size);
            using var fill = new SolidBrush(background);
            graphics.FillEllipse(fill, bounds);

            var scale = size / 16f;
            using var glyph = new Pen(GlyphColor, Math.Max(1.5f, 1.8f * scale))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };

            using var glyphBrush = new SolidBrush(GlyphColor);

            switch (state)
            {
                case TrayIconState.Connected:
                    graphics.DrawLines(
                        glyph,
                        [
                            new PointF(4.2f * scale, 8.4f * scale),
                            new PointF(6.8f * scale, 11.0f * scale),
                            new PointF(11.8f * scale, 5.2f * scale),
                        ]);
                    break;

                case TrayIconState.Disconnected:
                    graphics.DrawLine(
                        glyph,
                        new PointF(4.6f * scale, 11.4f * scale),
                        new PointF(11.4f * scale, 4.6f * scale));
                    break;

                case TrayIconState.Busy:
                    for (var index = 0; index < 3; index++)
                    {
                        var centerX = (5.0f + (index * 3.0f)) * scale;
                        graphics.FillEllipse(glyphBrush, centerX - (0.9f * scale), (7.1f * scale), 1.8f * scale, 1.8f * scale);
                    }

                    break;

                default:
                    graphics.FillRectangle(glyphBrush, 7.2f * scale, 4.2f * scale, 1.6f * scale, 5.0f * scale);
                    graphics.FillEllipse(glyphBrush, 7.1f * scale, 10.4f * scale, 1.8f * scale, 1.8f * scale);
                    break;
            }
        }

        return FromBitmap(bitmap);
    }

    private static Icon FromBitmap(Bitmap bitmap)
    {
        var handle = bitmap.GetHicon();

        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
