using System.Runtime.ExceptionServices;
using Foundation;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using StardewMobile.AndroidShim;
using UIKit;

namespace StardewMobileHost.iOS;

/// <summary>
/// Custom ContentTypeReader for Stardew Valley Mobile's Texture2D XNB format:
/// 1. Unpacks Stardew Mobile's (actual << 16) | powerOfTwo dimension fields.
/// 2. Software-decodes DXT1 / DXT3 / DXT5 (used by SpriteFonts and some assets) into RGBA32 (SurfaceFormat.Color)
///    because iOS OpenGLES does not support S3TC/DXT hardware textures.
/// </summary>
internal sealed class MobileTexture2DReader : ContentTypeReader<Texture2D>
{
    private static int _loadedCount;

    public static void Register()
    {
        ContentTypeReaderManager.AddTypeCreator(
            "Microsoft.Xna.Framework.Content.Texture2DReader",
            () => new MobileTexture2DReader());
        ContentTypeReaderManager.AddTypeCreator(
            "Microsoft.Xna.Framework.Content.Texture2DReader, MonoGame.Framework",
            () => new MobileTexture2DReader());
        ContentTypeReaderManager.AddTypeCreator(
            "Microsoft.Xna.Framework.Content.Texture2DReader, Microsoft.Xna.Framework.Graphics, Version=4.0.0.0, Culture=neutral, PublicKeyToken=842cf8be1de50553",
            () => new MobileTexture2DReader());
    }

    protected override Texture2D Read(ContentReader reader, Texture2D? existingInstance)
    {
        try
        {
            return ReadCore(reader, existingInstance);
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[MobileTexture2DReader] ERROR loading '{reader.AssetName}': {ex}");
            throw;
        }
    }

    private Texture2D ReadCore(ContentReader reader, Texture2D? existingInstance)
    {
        int idx = Interlocked.Increment(ref _loadedCount);
        if (idx <= 5 || idx % 10 == 0)
            HostLogger.Log($"[Tex #{idx}] Loading '{reader.AssetName}'...");

        var surfaceFormat = (SurfaceFormat)reader.ReadInt32();
        uint rawWidth = reader.ReadUInt32();
        uint rawHeight = reader.ReadUInt32();
        int levelCount = reader.ReadInt32();

        int actualWidth, width;
        if ((rawWidth & 0xFFFF0000u) != 0)
        {
            actualWidth = (int)(rawWidth >> 16);
            width = (int)(rawWidth & 0xFFFFu);
        }
        else
        {
            actualWidth = width = (int)rawWidth;
        }

        int actualHeight, height;
        if ((rawHeight & 0xFFFF0000u) != 0)
        {
            actualHeight = (int)(rawHeight >> 16);
            height = (int)(rawHeight & 0xFFFFu);
        }
        else
        {
            actualHeight = height = (int)rawHeight;
        }

        var gdService = (IGraphicsDeviceService)reader.ContentManager.ServiceProvider
            .GetService(typeof(IGraphicsDeviceService))!;
        var graphicsDevice = gdService.GraphicsDevice;

        int levelCountOutput = levelCount;
        if (levelCount > 1 && (!IsPowerOfTwo(width) || !IsPowerOfTwo(height)))
        {
            levelCountOutput = 1;
        }

        // Convert unsupported DXT1/DXT3/DXT5 formats to RGBA32 (SurfaceFormat.Color) on iOS
        bool isDxt1 = surfaceFormat is SurfaceFormat.Dxt1 or SurfaceFormat.Dxt1SRgb or SurfaceFormat.Dxt1a;
        bool isDxt3 = surfaceFormat is SurfaceFormat.Dxt3 or SurfaceFormat.Dxt3SRgb;
        bool isDxt5 = surfaceFormat is SurfaceFormat.Dxt5 or SurfaceFormat.Dxt5SRgb;
        var targetFormat = (isDxt1 || isDxt3 || isDxt5) ? SurfaceFormat.Color : surfaceFormat;

        bool cropToActual =
            actualWidth > 0 && actualHeight > 0 &&
            (actualWidth < width || actualHeight < height) &&
            targetFormat == SurfaceFormat.Color &&
            levelCountOutput == 1;

        int finalWidth = cropToActual ? actualWidth : width;
        int finalHeight = cropToActual ? actualHeight : height;

        var mipData = new byte[levelCount][];
        var mipSizes = new int[levelCount];
        for (int level = 0; level < levelCount; level++)
        {
            int dataSize = reader.ReadInt32();
            byte[] raw = reader.ReadBytes(dataSize);
            int lw = Math.Max(1, width >> level);
            int lh = Math.Max(1, height >> level);

            if (isDxt1)
            {
                raw = DecompressDxt1(raw, lw, lh);
                dataSize = raw.Length;
            }
            else if (isDxt3)
            {
                raw = DecompressDxt3(raw, lw, lh);
                dataSize = raw.Length;
            }
            else if (isDxt5)
            {
                raw = DecompressDxt5(raw, lw, lh);
                dataSize = raw.Length;
            }

            if (cropToActual && level == 0)
            {
                raw = CropRgba32(raw, width, height, actualWidth, actualHeight);
                dataSize = raw.Length;
            }

            mipData[level] = raw;
            mipSizes[level] = dataSize;
        }

        Texture2D texture = existingInstance!;
        RunOnMainThread(() =>
        {
            texture ??= new Texture2D(graphicsDevice, finalWidth, finalHeight, levelCountOutput > 1, targetFormat);
            MonoGameCompatShim.SetImageSize(texture, finalWidth, finalHeight);

            for (int level = 0; level < levelCountOutput; level++)
            {
                texture.SetData(level, null, mipData[level], 0, mipSizes[level]);
            }
        });

        return texture;
    }

    private static byte[] CropRgba32(byte[] src, int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        int copyW = Math.Min(srcWidth, dstWidth);
        int copyH = Math.Min(srcHeight, dstHeight);
        int srcStride = srcWidth * 4;
        int dstStride = dstWidth * 4;
        int rowBytes = copyW * 4;
        byte[] dst = new byte[dstWidth * dstHeight * 4];
        for (int y = 0; y < copyH; y++)
        {
            int srcOff = y * srcStride;
            if (srcOff + rowBytes > src.Length) break;
            Buffer.BlockCopy(src, srcOff, dst, y * dstStride, rowBytes);
        }
        return dst;
    }

    private static bool IsPowerOfTwo(int v) => v > 0 && (v & (v - 1)) == 0;

    private static void UnpackRgb565(ushort c, out byte r, out byte g, out byte b)
    {
        r = (byte)((((c >> 11) & 31) * 527 + 23) >> 6);
        g = (byte)((((c >> 5) & 63) * 259 + 33) >> 6);
        b = (byte)(((c & 31) * 527 + 23) >> 6);
    }

    private static byte[] DecompressDxt1(byte[] src, int width, int height)
    {
        byte[] dst = new byte[width * height * 4];
        int bxCount = (width + 3) / 4;
        int byCount = (height + 3) / 4;
        int pos = 0;

        Span<byte> r = stackalloc byte[4];
        Span<byte> g = stackalloc byte[4];
        Span<byte> b = stackalloc byte[4];
        Span<byte> a = stackalloc byte[4];

        for (int by = 0; by < byCount; by++)
        {
            for (int bx = 0; bx < bxCount; bx++)
            {
                if (pos + 8 > src.Length) return dst;
                ushort c0 = (ushort)(src[pos] | (src[pos + 1] << 8));
                ushort c1 = (ushort)(src[pos + 2] | (src[pos + 3] << 8));
                uint bits = (uint)(src[pos + 4] | (src[pos + 5] << 8) | (src[pos + 6] << 16) | (src[pos + 7] << 24));
                pos += 8;

                UnpackRgb565(c0, out r[0], out g[0], out b[0]); a[0] = 255;
                UnpackRgb565(c1, out r[1], out g[1], out b[1]); a[1] = 255;
                if (c0 > c1)
                {
                    r[2] = (byte)((2 * r[0] + r[1] + 1) / 3);
                    g[2] = (byte)((2 * g[0] + g[1] + 1) / 3);
                    b[2] = (byte)((2 * b[0] + b[1] + 1) / 3); a[2] = 255;
                    r[3] = (byte)((r[0] + 2 * r[1] + 1) / 3);
                    g[3] = (byte)((g[0] + 2 * g[1] + 1) / 3);
                    b[3] = (byte)((b[0] + 2 * b[1] + 1) / 3); a[3] = 255;
                }
                else
                {
                    r[2] = (byte)((r[0] + r[1]) >> 1);
                    g[2] = (byte)((g[0] + g[1]) >> 1);
                    b[2] = (byte)((b[0] + b[1]) >> 1); a[2] = 255;
                    r[3] = g[3] = b[3] = a[3] = 0;
                }

                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        int ci = (int)((bits >> (2 * (py * 4 + px))) & 3);
                        if (x >= width) continue;
                        int o = (y * width + x) * 4;
                        dst[o] = r[ci]; dst[o + 1] = g[ci]; dst[o + 2] = b[ci]; dst[o + 3] = a[ci];
                    }
                }
            }
        }
        return dst;
    }

    private static byte[] DecompressDxt3(byte[] src, int width, int height)
    {
        byte[] dst = new byte[width * height * 4];
        int bxCount = (width + 3) / 4;
        int byCount = (height + 3) / 4;
        int pos = 0;

        Span<byte> r = stackalloc byte[4];
        Span<byte> g = stackalloc byte[4];
        Span<byte> b = stackalloc byte[4];

        for (int by = 0; by < byCount; by++)
        {
            for (int bx = 0; bx < bxCount; bx++)
            {
                if (pos + 16 > src.Length) return dst;
                int aOff = pos;
                pos += 8;

                ushort c0 = (ushort)(src[pos] | (src[pos + 1] << 8));
                ushort c1 = (ushort)(src[pos + 2] | (src[pos + 3] << 8));
                uint bits = (uint)(src[pos + 4] | (src[pos + 5] << 8) | (src[pos + 6] << 16) | (src[pos + 7] << 24));
                pos += 8;

                UnpackRgb565(c0, out r[0], out g[0], out b[0]);
                UnpackRgb565(c1, out r[1], out g[1], out b[1]);
                r[2] = (byte)((2 * r[0] + r[1] + 1) / 3);
                g[2] = (byte)((2 * g[0] + g[1] + 1) / 3);
                b[2] = (byte)((2 * b[0] + b[1] + 1) / 3);
                r[3] = (byte)((r[0] + 2 * r[1] + 1) / 3);
                g[3] = (byte)((g[0] + 2 * g[1] + 1) / 3);
                b[3] = (byte)((b[0] + 2 * b[1] + 1) / 3);

                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        int idx = py * 4 + px;
                        if (x >= width) continue;

                        byte ab = src[aOff + (idx >> 1)];
                        int a4 = ((idx & 1) == 0) ? (ab & 0x0F) : (ab >> 4);
                        byte alpha = (byte)((a4 << 4) | a4);

                        int ci = (int)((bits >> (2 * idx)) & 3);
                        int o = (y * width + x) * 4;
                        dst[o] = r[ci]; dst[o + 1] = g[ci]; dst[o + 2] = b[ci]; dst[o + 3] = alpha;
                    }
                }
            }
        }
        return dst;
    }

    private static byte[] DecompressDxt5(byte[] src, int width, int height)
    {
        byte[] dst = new byte[width * height * 4];
        int bxCount = (width + 3) / 4;
        int byCount = (height + 3) / 4;
        int pos = 0;

        Span<byte> a = stackalloc byte[8];
        Span<byte> r = stackalloc byte[4];
        Span<byte> g = stackalloc byte[4];
        Span<byte> b = stackalloc byte[4];

        for (int by = 0; by < byCount; by++)
        {
            for (int bx = 0; bx < bxCount; bx++)
            {
                if (pos + 16 > src.Length) return dst;
                a[0] = src[pos];
                a[1] = src[pos + 1];
                ulong aBits = 0;
                for (int k = 0; k < 6; k++) aBits |= (ulong)src[pos + 2 + k] << (8 * k);
                pos += 8;

                if (a[0] > a[1])
                {
                    a[2] = (byte)((6 * a[0] + 1 * a[1] + 3) / 7);
                    a[3] = (byte)((5 * a[0] + 2 * a[1] + 3) / 7);
                    a[4] = (byte)((4 * a[0] + 3 * a[1] + 3) / 7);
                    a[5] = (byte)((3 * a[0] + 4 * a[1] + 3) / 7);
                    a[6] = (byte)((2 * a[0] + 5 * a[1] + 3) / 7);
                    a[7] = (byte)((1 * a[0] + 6 * a[1] + 3) / 7);
                }
                else
                {
                    a[2] = (byte)((4 * a[0] + 1 * a[1] + 2) / 5);
                    a[3] = (byte)((3 * a[0] + 2 * a[1] + 2) / 5);
                    a[4] = (byte)((2 * a[0] + 3 * a[1] + 2) / 5);
                    a[5] = (byte)((1 * a[0] + 4 * a[1] + 2) / 5);
                    a[6] = 0;
                    a[7] = 255;
                }

                ushort c0 = (ushort)(src[pos] | (src[pos + 1] << 8));
                ushort c1 = (ushort)(src[pos + 2] | (src[pos + 3] << 8));
                uint bits = (uint)(src[pos + 4] | (src[pos + 5] << 8) | (src[pos + 6] << 16) | (src[pos + 7] << 24));
                pos += 8;

                UnpackRgb565(c0, out r[0], out g[0], out b[0]);
                UnpackRgb565(c1, out r[1], out g[1], out b[1]);
                r[2] = (byte)((2 * r[0] + r[1] + 1) / 3);
                g[2] = (byte)((2 * g[0] + g[1] + 1) / 3);
                b[2] = (byte)((2 * b[0] + b[1] + 1) / 3);
                r[3] = (byte)((r[0] + 2 * r[1] + 1) / 3);
                g[3] = (byte)((g[0] + 2 * g[1] + 1) / 3);
                b[3] = (byte)((b[0] + 2 * b[1] + 1) / 3);

                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        int idx = py * 4 + px;
                        if (x >= width) continue;

                        int ai = (int)((aBits >> (3 * idx)) & 7);
                        int ci = (int)((bits >> (2 * idx)) & 3);
                        int o = (y * width + x) * 4;
                        dst[o] = r[ci]; dst[o + 1] = g[ci]; dst[o + 2] = b[ci]; dst[o + 3] = a[ai];
                    }
                }
            }
        }
        return dst;
    }

    private static void RunOnMainThread(Action action)
    {
        if (NSThread.IsMain)
        {
            action();
            return;
        }

        using var done = new ManualResetEventSlim(false);
        Exception? captured = null;
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
            finally { done.Set(); }
        });
        done.Wait();
        if (captured != null)
            ExceptionDispatchInfo.Capture(captured).Throw();
    }
}
