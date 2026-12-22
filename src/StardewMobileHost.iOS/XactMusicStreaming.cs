using System.Reflection;
using System.Runtime.CompilerServices;
using Foundation;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using UIKit;

namespace StardewMobileHost.iOS;

/// <summary>
/// Implements XACT streaming WaveBank playback (Music.xwb — all 137 Stardew Valley soundtrack tracks)
/// on MonoGame.Framework.iOS 3.8.2 by detouring WaveBank.GetSoundEffectInstance via our 0% JIT engine.
/// Loads each track on demand from Music.xwb using MonoGame's built-in MS-ADPCM SoundEffect decoder
/// and keeps a small 3-track LRU cache so RAM stays tiny while supporting native looping, pause, and volume.
/// </summary>
internal static class XactMusicStreaming
{
    private static readonly object CacheLock = new();
    private static readonly LinkedList<CacheEntry> LruCache = new();
    private static readonly List<CacheEntry> PendingDispose = new();
    private static readonly List<SoundEffectInstance> PausedForBackground = new();
    private const int MaxCachedTracks = 3;
    private static NSObject? _resignObs;
    private static NSObject? _activeObs;

    private static FieldInfo? _fStreaming;
    private static FieldInfo? _fSounds;
    private static FieldInfo? _fStreams;
    private static FieldInfo? _fFileName;
    private static FieldInfo? _fPlayRegionOffset;
    private static FieldInfo? _fBankName;

    private static FieldInfo? _fSiFormat;
    private static FieldInfo? _fSiFileOffset;
    private static FieldInfo? _fSiFileLength;
    private static FieldInfo? _fSiLoopStart;
    private static FieldInfo? _fSiLoopLength;

    private static MethodInfo? _mDecodeFormat;
    private static MethodInfo? _mGetPooledInstance;
    private static ConstructorInfo? _ctorSoundEffectInternal;
    private static FieldInfo? _fIsXAct;

    private static bool _installed;
    public static bool IsMuted { get; set; }
    public static string CurrentTrackInfo { get; private set; } = "Idle";

    private sealed class CacheEntry
    {
        public string Key = "";
        public SoundEffect Effect = null!;
        public SoundEffectInstance? LastInstance;
    }

    public static void Install()
    {
        if (_installed || !HarmonyNativeBridge.IsReady) return;

        try
        {
            var wbType = typeof(WaveBank);
            const BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

            _fStreaming = wbType.GetField("_streaming", bf);
            _fSounds = wbType.GetField("_sounds", bf);
            _fStreams = wbType.GetField("_streams", bf);
            _fFileName = wbType.GetField("_waveBankFileName", bf);
            _fPlayRegionOffset = wbType.GetField("_playRegionOffset", bf);
            _fBankName = wbType.GetField("_bankName", bf);
            _mDecodeFormat = wbType.GetMethod("DecodeFormat", bf);

            var siType = wbType.GetNestedType("StreamInfo", BindingFlags.NonPublic | BindingFlags.Public);
            _fSiFormat = siType?.GetField("Format", bf);
            _fSiFileOffset = siType?.GetField("FileOffset", bf);
            _fSiFileLength = siType?.GetField("FileLength", bf);
            _fSiLoopStart = siType?.GetField("LoopStart", bf);
            _fSiLoopLength = siType?.GetField("LoopLength", bf);

            _mGetPooledInstance = typeof(SoundEffect).GetMethod("GetPooledInstance", bf);
            _fIsXAct = typeof(SoundEffectInstance).GetField("_isXAct", bf);
            _ctorSoundEffectInternal = typeof(SoundEffect)
                .GetConstructors(bf)
                .FirstOrDefault(c =>
                {
                    var p = c.GetParameters();
                    return p.Length == 7 && p[1].ParameterType == typeof(byte[]);
                });

            var origMethod = wbType.GetMethod("GetSoundEffectInstance", bf);
            var replMethod = typeof(XactMusicStreaming).GetMethod(nameof(DetouredGetSoundEffectInstance), BindingFlags.Static | BindingFlags.NonPublic);

            if (origMethod == null || replMethod == null || _ctorSoundEffectInternal == null || _mDecodeFormat == null || _fStreams == null)
            {
                HostLogger.Log("[XactMusic] Reflection bindings incomplete; streaming music disabled.");
                return;
            }

            if (HarmonyNativeBridge.TryDirectDetour(origMethod, replMethod))
            {
                _installed = true;
                RegisterLifecycleObservers();
                HostLogger.Log("[XactMusic] Detoured WaveBank.GetSoundEffectInstance -> on-demand MS-ADPCM Music.xwb streaming ACTIVE!");
            }
            else
            {
                HostLogger.Log("[XactMusic] Direct detour failed for WaveBank.GetSoundEffectInstance.");
            }
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[XactMusic] Install error: {ex}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SoundEffectInstance DetouredGetSoundEffectInstance(WaveBank self, int trackIndex, out bool streaming)
    {
        bool isStreaming = (bool)(_fStreaming!.GetValue(self) ?? false);
        if (!isStreaming)
        {
            streaming = false;
            var sounds = (SoundEffect[]?)_fSounds!.GetValue(self);
            var sfx = sounds![trackIndex];
            return (SoundEffectInstance)_mGetPooledInstance!.Invoke(sfx, new object[] { true })!;
        }

        streaming = true;
        return CreateStreamingTrackInstance(self, trackIndex);
    }

    private static SoundEffectInstance CreateStreamingTrackInstance(WaveBank self, int trackIndex)
    {
        string bankName = (_fBankName?.GetValue(self) as string) ?? "Music";
        string key = $"{bankName}#{trackIndex}";

        lock (CacheLock)
        {
            // Fast path: check LRU cache
            for (var node = LruCache.First; node != null; node = node.Next)
            {
                if (node.Value.Key == key && !node.Value.Effect.IsDisposed)
                {
                    LruCache.Remove(node);
                    LruCache.AddFirst(node);
                    var inst = node.Value.Effect.CreateInstance();
                    _fIsXAct?.SetValue(inst, true);
                    if (IsMuted) inst.Volume = 0f;
                    node.Value.LastInstance = inst;
                    CurrentTrackInfo = $"{bankName} track #{trackIndex}";
                    return inst;
                }
            }
        }

        var streams = (Array)_fStreams!.GetValue(self)!;
        object streamInfo = streams.GetValue(trackIndex)!;
        int format = (int)_fSiFormat!.GetValue(streamInfo)!;
        int fileOffset = (int)_fSiFileOffset!.GetValue(streamInfo)!;
        int fileLength = (int)_fSiFileLength!.GetValue(streamInfo)!;
        int loopStart = (int)_fSiLoopStart!.GetValue(streamInfo)!;
        int loopLength = (int)_fSiLoopLength!.GetValue(streamInfo)!;

        int playRegionOffset = (int)_fPlayRegionOffset!.GetValue(self)!;
        string rawFileName = (string)_fFileName!.GetValue(self)!;

        byte[] audioBytes;
        using (var fs = OpenWaveBankStream(rawFileName))
        {
            fs.Seek((long)playRegionOffset + fileOffset, SeekOrigin.Begin);
            audioBytes = new byte[fileLength];
            int read = 0;
            while (read < fileLength)
            {
                int n = fs.Read(audioBytes, read, fileLength - read);
                if (n <= 0) break;
                read += n;
            }
        }

        object?[] decodeArgs = new object?[] { format, null, 0, 0, 0 };
        _mDecodeFormat!.Invoke(self, decodeArgs);
        object codec = decodeArgs[1]!;
        int channels = (int)decodeArgs[2]!;
        int rate = (int)decodeArgs[3]!;
        int alignment = (int)decodeArgs[4]!;

        var effect = (SoundEffect)_ctorSoundEffectInternal!.Invoke(new object[]
        {
            codec, audioBytes, channels, rate, alignment, loopStart, loopLength
        })!;

        var instance = effect.CreateInstance();
        _fIsXAct?.SetValue(instance, true);
        if (IsMuted) instance.Volume = 0f;

        lock (CacheLock)
        {
            CleanupPendingDisposalsLocked();
            LruCache.AddFirst(new CacheEntry { Key = key, Effect = effect, LastInstance = instance });
            while (LruCache.Count > MaxCachedTracks)
            {
                var tail = LruCache.Last!;
                LruCache.RemoveLast();
                TryDisposeOrDeferLocked(tail.Value);
            }
        }

        CurrentTrackInfo = $"{bankName} track #{trackIndex} ({rate / 1000.0:F1}kHz {(channels == 2 ? "Stereo" : "Mono")})";
        HostLogger.Log($"[XactMusic] Loaded {CurrentTrackInfo} ({fileLength / 1024} KB MS-ADPCM)");
        return instance;
    }

    private static Stream OpenWaveBankStream(string rawFileName)
    {
        if (Path.IsPathRooted(rawFileName) && File.Exists(rawFileName))
            return File.OpenRead(rawFileName);

        string normalized = rawFileName.Replace('\\', '/').TrimStart('/');
        string candidate = Path.Combine(HostLogger.DocumentsDir, "GameData", normalized);
        if (File.Exists(candidate))
            return File.OpenRead(candidate);

        return TitleContainer.OpenStream(rawFileName);
    }

    private static void TryDisposeOrDeferLocked(CacheEntry entry)
    {
        try
        {
            if (entry.Effect.IsDisposed) return;
            if (entry.LastInstance == null || entry.LastInstance.IsDisposed || entry.LastInstance.State == SoundState.Stopped)
            {
                entry.Effect.Dispose();
                return;
            }
        }
        catch
        {
            try { entry.Effect.Dispose(); } catch { }
            return;
        }
        PendingDispose.Add(entry);
    }

    private static void CleanupPendingDisposalsLocked()
    {
        for (int i = PendingDispose.Count - 1; i >= 0; i--)
        {
            var entry = PendingDispose[i];
            try
            {
                if (entry.Effect.IsDisposed)
                {
                    PendingDispose.RemoveAt(i);
                }
                else if (entry.LastInstance == null || entry.LastInstance.IsDisposed || entry.LastInstance.State == SoundState.Stopped)
                {
                    entry.Effect.Dispose();
                    PendingDispose.RemoveAt(i);
                }
            }
            catch
            {
                PendingDispose.RemoveAt(i);
            }
        }
    }

    private static void RegisterLifecycleObservers()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_resignObs != null) return;
            _resignObs = UIApplication.Notifications.ObserveWillResignActive((_, _) =>
            {
                lock (CacheLock)
                {
                    PausedForBackground.Clear();
                    foreach (var entry in LruCache)
                    {
                        try
                        {
                            if (entry.LastInstance != null && !entry.LastInstance.IsDisposed && entry.LastInstance.State == SoundState.Playing)
                            {
                                entry.LastInstance.Pause();
                                PausedForBackground.Add(entry.LastInstance);
                            }
                        }
                        catch { }
                    }
                }
            });
            _activeObs = UIApplication.Notifications.ObserveDidBecomeActive((_, _) =>
            {
                lock (CacheLock)
                {
                    foreach (var inst in PausedForBackground)
                    {
                        try
                        {
                            if (!inst.IsDisposed && inst.State == SoundState.Paused)
                                inst.Resume();
                        }
                        catch { }
                    }
                    PausedForBackground.Clear();
                }
            });
        });
    }

    public static void ToggleMute()
    {
        IsMuted = !IsMuted;
        lock (CacheLock)
        {
            foreach (var entry in LruCache)
            {
                try
                {
                    if (entry.LastInstance != null && !entry.LastInstance.IsDisposed)
                        entry.LastInstance.Volume = IsMuted ? 0f : 1f;
                }
                catch { }
            }
        }
    }
}
