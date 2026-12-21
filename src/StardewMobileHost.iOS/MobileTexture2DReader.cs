using System.Runtime.ExceptionServices;
using Foundation;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using StardewMobile.AndroidShim;
using UIKit;

namespace StardewMobileHost.iOS;

/// <summary>
/// Custom ContentTypeReader for Stardew Valley Mobile's Texture2D XNB format.
/// Stardew Mobile packs (actualWidth << 16) | powerOfTwoWidth and (actualHeight << 16) | powerOfTwoHeight
/// into the two uint32 dimension fields of Texture2D XNB files.
/// </summary>
internal sealed class MobileTexture2DReader : ContentTypeReader<Texture2D>
{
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

    private static int _loadedCount;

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

        // Read all mipmap buffers from the stream first (safe on any thread)
        var mipData = new byte[levelCount][];
        var mipSizes = new int[levelCount];
        for (int level = 0; level < levelCount; level++)
        {
            int dataSize = reader.ReadInt32();
            mipSizes[level] = dataSize;
            mipData[level] = reader.ReadBytes(dataSize);
        }

        Texture2D texture = existingInstance!;
        RunOnMainThread(() =>
        {
            texture ??= new Texture2D(graphicsDevice, width, height, levelCountOutput > 1, surfaceFormat);
            MonoGameCompatShim.SetImageSize(texture, actualWidth, actualHeight);

            for (int level = 0; level < levelCountOutput; level++)
            {
                texture.SetData(level, null, mipData[level], 0, mipSizes[level]);
            }
        });

        return texture;
    }

    private static bool IsPowerOfTwo(int v) => v > 0 && (v & (v - 1)) == 0;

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
