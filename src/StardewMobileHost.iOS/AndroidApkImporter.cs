using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace StardewMobileHost.iOS;

public sealed record ApkImportResult(
    int ContentFilesExtracted,
    int CompanionDllsExtracted,
    int RewrittenAssemblyRefs,
    int MonoGameCompatPatches,
    string OutputGameDllPath);

/// <summary>
/// On-device Android Stardew Valley (.apk / .apks / .xapk / .apkm) extractor and Mono.Cecil rewriter.
/// Runs directly on iOS with low memory usage (streams nested APKs via temp files, never loads 300MB into RAM):
///   1. Extracts assets/Content/** (3,550+ XNB & XACT audio files — byte-identical to iOS Content/)
///   2. Unpacks Xamarin/.NET Android AssemblyStore v1 & v2 (XABA + ELF libassemblies.*.blob.so + XALZ LZ4)
///   3. Rewrites StardewValley.dll -> StardewValley.Mobile.iOS.dll onto StardewMobile.AndroidShim via Mono.Cecil
/// </summary>
public static class AndroidApkImporter
{
    private static readonly byte[] XabaMagic = "XABA"u8.ToArray();
    private static readonly byte[] XalzMagic = "XALZ"u8.ToArray();

    private static bool IsRu =>
#if IOS
        L10n.IsRu;
#else
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase);
#endif
    private static string T(string en, string ru) => IsRu ? ru : en;

    private static readonly HashSet<string> CompanionDllNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "StardewValley.GameData.dll",
        "xTile.dll",
        "BmFont.dll",
        "Lidgren.Network.dll",
        "System.Data.HashFunction.Interfaces.dll",
        "System.Data.HashFunction.Core.dll",
        "System.Data.HashFunction.xxHash.dll"
    };

    private static readonly HashSet<string> AndroidAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mono.Android",
        "Mono.Android.Export",
        "Java.Interop",
        "Xamarin.AndroidX.DocumentFile",
        "Xamarin.AndroidX.Core",
        "LicensingServiceHelper",
        "_Microsoft.Android.Resource.Designer"
    };

    private static readonly string[] AndroidAttributeNamespaces =
    {
        "Android.App",
        "Android.Runtime",
        "Java.Interop"
    };

    public static bool IsAndroidPackage(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            string n = entry.FullName.Replace('\\', '/');
            if (n.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("AndroidManifest.xml", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("assets/Content/", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("libassemblies", StringComparison.OrdinalIgnoreCase) ||
                n.EndsWith("assemblies.blob", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static ApkImportResult ImportFromApkOrBundle(
        string packagePath,
        string gameDataDir,
        Action<string>? onProgress = null)
    {
        Directory.CreateDirectory(gameDataDir);
        string contentOutDir = Path.Combine(gameDataDir, "Content");
        Directory.CreateDirectory(contentOutDir);

        string tempWorkDir = Path.Combine(Path.GetTempPath(), "sdv_apk_import_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempWorkDir);

        int contentExtracted = 0;
        var extractedDlls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            onProgress?.Invoke(T("Inspecting game package…", "Анализ файла игры…"));
            ProcessZipFile(packagePath, tempWorkDir, contentOutDir, extractedDlls, ref contentExtracted, onProgress);

            if (!extractedDlls.TryGetValue("StardewValley.dll", out string? rawSdvDll) || !File.Exists(rawSdvDll))
            {
                throw new InvalidOperationException(T(
                    "StardewValley.dll was not found inside this package. Please select the full Android Stardew Valley file (.apk / .apks / .xapk).",
                    "Внутри файла не найдена сборка StardewValley.dll. Убедитесь, что выбран полный Android-файл Stardew Valley (.apk / .apks / .xapk)."));
            }

            // Copy companion game DLLs into GameData/
            int companionsCopied = 0;
            foreach (string companion in CompanionDllNames)
            {
                if (extractedDlls.TryGetValue(companion, out string? src) && File.Exists(src))
                {
                    File.Copy(src, Path.Combine(gameDataDir, companion), overwrite: true);
                    companionsCopied++;
                }
            }

            // Rewrite StardewValley.dll -> StardewValley.Mobile.iOS.dll on-device via Mono.Cecil
            onProgress?.Invoke(T("Adapting StardewValley.dll for iOS…", "Адаптация StardewValley.dll для iOS…"));
            string outGameDll = Path.Combine(gameDataDir, "StardewValley.Mobile.iOS.dll");
            var (rewrittenRefs, mgPatches) = RewriteAndroidAssemblyForIos(rawSdvDll, outGameDll, gameDataDir);

            if (contentExtracted == 0 && (!Directory.Exists(contentOutDir) || !Directory.EnumerateFiles(contentOutDir, "*.xnb", SearchOption.AllDirectories).Any()))
            {
                throw new InvalidOperationException(T(
                    "assets/Content/ was not found in this APK. If your game uses Split APKs, please select the complete .apks / .xapk bundle.",
                    "В этом APK не найдена папка assets/Content/. Если игра разбита на несколько файлов (Split APK), выберите полный архив .apks / .xapk."));
            }

            return new ApkImportResult(contentExtracted, companionsCopied, rewrittenRefs, mgPatches, outGameDll);
        }
        finally
        {
            try { if (Directory.Exists(tempWorkDir)) Directory.Delete(tempWorkDir, recursive: true); } catch { }
        }
    }

    private static void ProcessZipFile(
        string zipPath,
        string tempWorkDir,
        string contentOutDir,
        Dictionary<string, string> extractedDlls,
        ref int contentExtracted,
        Action<string>? onProgress)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries;

        // Check if this archive is a bundle containing nested .apk files (e.g. .apks / .xapk / .apkm)
        var nestedApks = entries
            .Where(e => !e.FullName.EndsWith('/') && e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Contains("arm64", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        if (nestedApks.Count > 0)
        {
            foreach (var nested in nestedApks)
            {
                string nestedName = Path.GetFileName(nested.FullName.Replace('\\', '/'));
                // Skip non-arm64 ABI splits if we already have arm64 or if it's clearly x86/armeabi-v7a when arm64 exists
                bool hasArm64Split = nestedApks.Any(a => a.FullName.Contains("arm64", StringComparison.OrdinalIgnoreCase));
                if (hasArm64Split && (nestedName.Contains("armeabi", StringComparison.OrdinalIgnoreCase) || nestedName.Contains("x86", StringComparison.OrdinalIgnoreCase)))
                    continue;

                onProgress?.Invoke(T($"Extracting {nestedName}…", $"Распаковка {nestedName}…"));
                string tmpApk = Path.Combine(tempWorkDir, Guid.NewGuid().ToString("N")[..6] + "_" + nestedName);
                try
                {
                    using (var src = nested.Open())
                    using (var dst = File.Create(tmpApk))
                        src.CopyTo(dst, 65536);

                    ProcessZipFile(tmpApk, tempWorkDir, contentOutDir, extractedDlls, ref contentExtracted, onProgress);
                }
                finally
                {
                    try { if (File.Exists(tmpApk)) File.Delete(tmpApk); } catch { }
                }
            }
        }

        // 1. Extract assets/Content/** entries (streaming, low RAM)
        var contentEntries = entries
            .Where(e => !e.FullName.EndsWith('/') &&
                        e.FullName.Replace('\\', '/').StartsWith("assets/Content/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (contentEntries.Count > 0)
        {
            int total = contentEntries.Count;
            int localDone = 0;
            byte[] copyBuf = new byte[65536];

            foreach (var entry in contentEntries)
            {
                string norm = entry.FullName.Replace('\\', '/');
                string rel = norm["assets/Content/".Length..];
                if (string.IsNullOrEmpty(rel)) continue;

                string dest = Path.Combine(contentOutDir, rel.Replace('/', Path.DirectorySeparatorChar));
                string? destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

                using (var src = entry.Open())
                using (var dst = File.Create(dest))
                {
                    int read;
                    while ((read = src.Read(copyBuf, 0, copyBuf.Length)) > 0)
                        dst.Write(copyBuf, 0, read);
                }

                contentExtracted++;
                localDone++;
                if (localDone % 250 == 0 || localDone == total)
                    onProgress?.Invoke(T($"Extracting assets ({localDone} / {total})…", $"Распаковка ассетов ({localDone} / {total})…"));
            }
        }

        // 2. Classic assemblies/*.dll
        foreach (var entry in entries)
        {
            string norm = entry.FullName.Replace('\\', '/');
            if (norm.StartsWith("assemblies/", StringComparison.OrdinalIgnoreCase) &&
                norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(norm);
                if (!IsWantedGameDll(fileName)) continue;

                byte[] raw = ReadEntryBytes(entry);
                byte[] dllBytes = MaybeDecompressXalz(raw);
                SaveExtractedDll(fileName, dllBytes, tempWorkDir, extractedDlls);
            }
        }

        // 3. AssemblyStore v1 (assemblies/*.blob) & v2 (lib/*/libassemblies.*.blob.so)
        var manifestEntry = entries.FirstOrDefault(e => e.FullName.EndsWith("assemblies.manifest", StringComparison.OrdinalIgnoreCase));
        string manifestText = manifestEntry != null ? Encoding.UTF8.GetString(ReadEntryBytes(manifestEntry)) : "";

        var blobEntries = entries
            .Where(e =>
            {
                string n = e.FullName.Replace('\\', '/').ToLowerInvariant();
                return n.Contains("assemblies") && (n.EndsWith(".blob") || n.EndsWith(".blob.so"));
            })
            .OrderBy(e => e.FullName.Contains("arm64", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        foreach (var blobEntry in blobEntries)
        {
            // Skip secondary ABI blobs once we already found StardewValley.dll, MonoGame, and companions
            if (extractedDlls.ContainsKey("StardewValley.dll") &&
                extractedDlls.ContainsKey("MonoGame.Framework.dll") &&
                extractedDlls.Count >= CompanionDllNames.Count + 2)
                break;

            onProgress?.Invoke(T("Extracting .NET assemblies…", "Извлечение сборок .NET…"));
            byte[] rawBlob = ReadEntryBytes(blobEntry);
            int xabaOff = FindMagic(rawBlob, XabaMagic, Math.Min(rawBlob.Length, 131072));
            if (xabaOff < 0) continue;

            ExtractWantedFromXaba(rawBlob, xabaOff, manifestText, tempWorkDir, extractedDlls);
        }
    }

    private static bool IsWantedGameDll(string name) =>
        name.Equals("StardewValley.dll", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("MonoGame.Framework.dll", StringComparison.OrdinalIgnoreCase) ||
        CompanionDllNames.Contains(name);

    private static void SaveExtractedDll(string name, byte[] bytes, string tempWorkDir, Dictionary<string, string> extractedDlls)
    {
        if (extractedDlls.ContainsKey(name)) return;
        string path = Path.Combine(tempWorkDir, name);
        File.WriteAllBytes(path, bytes);
        extractedDlls[name] = path;
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream((int)Math.Min(entry.Length, int.MaxValue));
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static int FindMagic(byte[] data, byte[] magic, int searchLimit)
    {
        int max = Math.Min(data.Length, searchLimit) - magic.Length;
        for (int i = 0; i <= max; i++)
        {
            if (data[i] == magic[0] && data[i + 1] == magic[1] && data[i + 2] == magic[2] && data[i + 3] == magic[3])
                return i;
        }
        return -1;
    }

    private static void ExtractWantedFromXaba(
        byte[] rawBlob,
        int baseOff,
        string manifestText,
        string tempWorkDir,
        Dictionary<string, string> extractedDlls)
    {
        var blob = rawBlob.AsSpan(baseOff);
        uint versionRaw = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(4, 4));
        uint localCount = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(8, 4));
        uint field4 = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(16, 4));
        uint verMinor = versionRaw & 0xFFFF;

        var idxToName = new Dictionary<int, string>();
        if (!string.IsNullOrEmpty(manifestText))
        {
            foreach (string line in manifestText.Split('\n'))
            {
                var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5 && parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    if (uint.TryParse(parts[2], out uint blobId) && int.TryParse(parts[3], out int blobIdx))
                    {
                        string nm = parts[4].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? parts[4] : parts[4] + ".dll";
                        if (verMinor == 1 && blobId == field4)
                            idxToName[blobIdx] = nm;
                    }
                }
            }
        }

        int pos = verMinor == 1 ? 20 : (int)(20 + field4);
        for (int i = 0; i < localCount; i++)
        {
            if (pos + 28 > blob.Length) break;
            uint dataOff = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(pos + 4, 4));
            uint dataSz = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(pos + 8, 4));
            pos += 28;

            if (dataOff + dataSz > blob.Length) continue;

            // Fast skip for v1 manifest when assembly isn't needed
            if (idxToName.TryGetValue(i, out string? manifestName) && !IsWantedGameDll(manifestName))
                continue;

            byte[] rawEntry = blob.Slice((int)dataOff, (int)dataSz).ToArray();
            byte[] dllBytes = MaybeDecompressXalz(rawEntry);
            string? name = manifestName ?? ReadPeModuleName(dllBytes);
            if (name != null && IsWantedGameDll(name))
            {
                SaveExtractedDll(name, dllBytes, tempWorkDir, extractedDlls);
            }
        }
    }

    internal static byte[] MaybeDecompressXalz(byte[] data)
    {
        if (data.Length >= 12 &&
            data[0] == XalzMagic[0] && data[1] == XalzMagic[1] &&
            data[2] == XalzMagic[2] && data[3] == XalzMagic[3])
        {
            int uncompLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
            return Lz4DecompressBlock(data.AsSpan(12), uncompLen);
        }
        return data;
    }

    internal static byte[] Lz4DecompressBlock(ReadOnlySpan<byte> src, int uncompressedSize)
    {
        byte[] dst = new byte[uncompressedSize];
        int i = 0;
        int o = 0;
        int n = src.Length;

        while (i < n)
        {
            byte token = src[i++];
            int litLen = token >> 4;
            if (litLen == 15)
            {
                while (i < n)
                {
                    byte b = src[i++];
                    litLen += b;
                    if (b != 255) break;
                }
            }

            src.Slice(i, litLen).CopyTo(dst.AsSpan(o, litLen));
            i += litLen;
            o += litLen;
            if (i >= n) break;

            int offset = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i, 2));
            i += 2;
            if (offset == 0) throw new InvalidDataException("Invalid LZ4 offset 0");

            int matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                while (i < n)
                {
                    byte b = src[i++];
                    matchLen += b;
                    if (b != 255) break;
                }
            }

            int matchPos = o - offset;
            for (int j = 0; j < matchLen; j++)
                dst[o++] = dst[matchPos + j];
        }

        if (o != uncompressedSize)
            throw new InvalidDataException($"LZ4 size mismatch: got {o}, expected {uncompressedSize}");

        return dst;
    }

    internal static string? ReadPeModuleName(byte[] data)
    {
        try
        {
            if (data.Length < 0x100 || data[0] != (byte)'M' || data[1] != (byte)'Z')
                return null;

            var span = data.AsSpan();
            int peOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x3C, 4));
            int nsec = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(peOff + 6, 2));
            int optSz = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(peOff + 20, 2));
            int optOff = peOff + 24;
            ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(optOff, 2));
            int ddOff = optOff + (magic == 0x10B ? 96 : 112);
            uint clrRva = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(ddOff + 14 * 8, 4));
            if (clrRva == 0) return null;

            int secOff = optOff + optSz;
            var secs = new (uint vs, uint va, uint rs, uint rp)[nsec];
            for (int i = 0; i < nsec; i++)
            {
                int s = secOff + i * 40 + 8;
                secs[i] = (
                    BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(s, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(s + 4, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(s + 8, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(s + 12, 4)));
            }

            int RvaToOff(uint rva)
            {
                foreach (var (vs, va, rs, rp) in secs)
                {
                    if (rva >= va && rva < va + Math.Max(vs, rs))
                        return (int)(rp + (rva - va));
                }
                return -1;
            }

            int clrOff = RvaToOff(clrRva);
            if (clrOff < 0) return null;
            uint mdRva = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(clrOff + 8, 4));
            int mdOff = RvaToOff(mdRva);
            if (mdOff < 0) return null;

            int vlen = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(mdOff + 12, 4));
            int pos = mdOff + 16 + ((vlen + 3) & ~3) + 2;
            int nstreams = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos, 2));
            pos += 2;

            int strOff = -1;
            int tildeOff = -1;
            for (int i = 0; i < nstreams; i++)
            {
                int soff = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4));
                pos += 8;
                int end = Array.IndexOf(data, (byte)0, pos);
                string sname = Encoding.ASCII.GetString(data, pos, end - pos);
                pos = (end + 4) & ~3;
                if (sname == "#Strings") strOff = mdOff + soff;
                else if (sname == "#~") tildeOff = mdOff + soff;
            }

            if (strOff < 0 || tildeOff < 0) return null;

            byte hs = data[tildeOff + 6];
            int si = (hs & 1) != 0 ? 4 : 2;
            ulong vmask = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(tildeOff + 8, 8));
            int p = tildeOff + 24;
            for (int tid = 0; tid < 64; tid++)
            {
                if (((vmask >> tid) & 1) != 0) p += 4;
            }

            int nameIdx = si == 2
                ? BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(p + 2, 2))
                : (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(p + 2, 4));
            int nameEnd = Array.IndexOf(data, (byte)0, strOff + nameIdx);
            return Encoding.UTF8.GetString(data, strOff + nameIdx, nameEnd - (strOff + nameIdx));
        }
        catch
        {
            return null;
        }
    }

    private static (int RewrittenRefs, int MgPatches) RewriteAndroidAssemblyForIos(
        string inputDllPath,
        string outputDllPath,
        string gameDataDir)
    {
        var shimAssembly = typeof(StardewMobile.AndroidShim.IosMobilePlatformBridge).Assembly;
        var shimName = shimAssembly.GetName();
        var shimRef = new AssemblyNameReference(shimName.Name ?? "StardewMobile.AndroidShim", shimName.Version ?? new Version(1, 0, 0, 0));

        var resolver = new VersionTolerantAssemblyResolver();
        resolver.AddSearchDirectory(gameDataDir);
        string smapiInternal = Path.Combine(gameDataDir, "smapi-internal");
        if (Directory.Exists(smapiInternal)) resolver.AddSearchDirectory(smapiInternal);
        string? inputDir = Path.GetDirectoryName(Path.GetFullPath(inputDllPath));
        if (!string.IsNullOrEmpty(inputDir)) resolver.AddSearchDirectory(inputDir);
        string? shimDir = Path.GetDirectoryName(shimAssembly.Location);
        if (!string.IsNullOrEmpty(shimDir)) resolver.AddSearchDirectory(shimDir);
        if (!string.IsNullOrEmpty(AppContext.BaseDirectory)) resolver.AddSearchDirectory(AppContext.BaseDirectory);

        using var asm = AssemblyDefinition.ReadAssembly(inputDllPath, new ReaderParameters
        {
            ReadWrite = false,
            InMemory = true,
            AssemblyResolver = resolver
        });
        var module = asm.MainModule;

        int rewrittenRefs = 0;
        var existingShimRef = module.AssemblyReferences.FirstOrDefault(r =>
            string.Equals(r.Name, shimRef.Name, StringComparison.OrdinalIgnoreCase));

        var androidRefs = module.AssemblyReferences
            .Where(r => AndroidAssemblyNames.Contains(r.Name))
            .ToList();

        foreach (var aref in androidRefs)
        {
            rewrittenRefs++;
            if (existingShimRef == null)
            {
                aref.Name = shimRef.Name;
                aref.Version = shimRef.Version;
                aref.PublicKeyToken = Array.Empty<byte>();
                aref.Culture = string.Empty;
                existingShimRef = aref;
            }
            else
            {
                foreach (var tr in module.GetTypeReferences())
                {
                    if (tr.Scope is AssemblyNameReference scopeRef &&
                        string.Equals(scopeRef.Name, aref.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        tr.Scope = existingShimRef;
                    }
                }
                module.AssemblyReferences.Remove(aref);
            }
        }

        if (existingShimRef != null)
        {
            foreach (var tr in module.GetTypeReferences())
            {
                if (tr.FullName == "Microsoft.Xna.Framework.AndroidGameActivity")
                    tr.Scope = existingShimRef;
            }
        }

        var mgRef = module.AssemblyReferences.FirstOrDefault(r =>
            string.Equals(r.Name, "MonoGame.Framework", StringComparison.OrdinalIgnoreCase));
        if (mgRef != null)
            mgRef.Version = new Version(3, 8, 2, 1105);

        int mgPatches = 0;
        if (existingShimRef != null)
        {
            var compatType = new TypeReference("StardewMobile.AndroidShim", "MonoGameCompatShim", module, existingShimRef);
            var bridgeType = new TypeReference("StardewMobile.AndroidShim", "IosMobilePlatformBridge", module, existingShimRef);
            var activityType = new TypeReference("Microsoft.Xna.Framework", "AndroidGameActivity", module, existingShimRef);

            var getActivityMethod = new MethodReference("GetActivity", activityType, compatType);
            var eventHandlerOfEventArgs = module.ImportReference(typeof(EventHandler<EventArgs>));

            var addExitingMethod = new MethodReference("AddExiting", module.TypeSystem.Void, compatType);
            addExitingMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            addExitingMethod.Parameters.Add(new ParameterDefinition(eventHandlerOfEventArgs));

            var removeExitingMethod = new MethodReference("RemoveExiting", module.TypeSystem.Void, compatType);
            removeExitingMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            removeExitingMethod.Parameters.Add(new ParameterDefinition(eventHandlerOfEventArgs));

            var addTextInputMethod = new MethodReference("AddTextInput", module.TypeSystem.Void, compatType);
            addTextInputMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            addTextInputMethod.Parameters.Add(new ParameterDefinition(module.ImportReference(typeof(Delegate))));

            var removeTextInputMethod = new MethodReference("RemoveTextInput", module.TypeSystem.Void, compatType);
            removeTextInputMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            removeTextInputMethod.Parameters.Add(new ParameterDefinition(module.ImportReference(typeof(Delegate))));

            var setImageSizeMethod = new MethodReference("SetImageSize", module.TypeSystem.Void, compatType);
            setImageSizeMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            setImageSizeMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            setImageSizeMethod.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

            var textureTuckField = new FieldReference("TextureTuckAmount", module.TypeSystem.Single, compatType);
            var getContentDirMethod = new MethodReference("GetGameContentDirectory", module.TypeSystem.String, bridgeType);

            var tex2dType = mgRef != null ? new TypeReference("Microsoft.Xna.Framework.Graphics", "Texture2D", module, mgRef) : null;
            var texWidthMethod = tex2dType != null ? new MethodReference("get_Width", module.TypeSystem.Int32, tex2dType) { HasThis = true } : null;
            var texHeightMethod = tex2dType != null ? new MethodReference("get_Height", module.TypeSystem.Int32, tex2dType) { HasThis = true } : null;

            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody) continue;
                    var il = method.Body.Instructions;
                    for (int i = 0; i < il.Count; i++)
                    {
                        var ins = il[i];
                        if (ins.Operand is MethodReference mr)
                        {
                            string fn = $"{mr.DeclaringType?.FullName}::{mr.Name}";
                            switch (fn)
                            {
                                case "Microsoft.Xna.Framework.Game::get_Activity":
                                    ins.OpCode = OpCodes.Call; ins.Operand = getActivityMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.Game::add_Exiting":
                                    ins.OpCode = OpCodes.Call; ins.Operand = addExitingMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.Game::remove_Exiting":
                                    ins.OpCode = OpCodes.Call; ins.Operand = removeExitingMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.GameWindow::add_TextInput":
                                    ins.OpCode = OpCodes.Call; ins.Operand = addTextInputMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.GameWindow::remove_TextInput":
                                    ins.OpCode = OpCodes.Call; ins.Operand = removeTextInputMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.Graphics.Texture2D::get_ActualWidth" when texWidthMethod != null:
                                    ins.Operand = texWidthMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.Graphics.Texture2D::get_ActualHeight" when texHeightMethod != null:
                                    ins.Operand = texHeightMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.Graphics.Texture2D::SetImageSize":
                                    ins.OpCode = OpCodes.Call; ins.Operand = setImageSizeMethod; mgPatches++; break;
                                case "Microsoft.Xna.Framework.Content.ContentManager::set_RootDirectory":
                                    if (i > 0 && il[i - 1].OpCode == OpCodes.Ldstr &&
                                        string.Equals(il[i - 1].Operand as string, "Content", StringComparison.OrdinalIgnoreCase))
                                    {
                                        il[i - 1].OpCode = OpCodes.Call;
                                        il[i - 1].Operand = getContentDirMethod;
                                        mgPatches++;
                                    }
                                    break;
                            }
                        }
                        else if (ins.Operand is FieldReference fr &&
                                 fr.DeclaringType?.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch" &&
                                 fr.Name == "TextureTuckAmount")
                        {
                            ins.Operand = textureTuckField;
                            mgPatches++;
                        }
                    }
                }
            }
        }

        // Fix AudioCategory ValueType vs ReferenceType mismatch
        const string audioCatName = "Microsoft.Xna.Framework.Audio.AudioCategory";
        void FixAudioCatType(TypeReference? tr)
        {
            if (tr != null && tr.FullName == audioCatName && !tr.IsValueType)
            {
                tr.IsValueType = true;
                mgPatches++;
            }
        }
        foreach (var tr in module.GetTypeReferences()) FixAudioCatType(tr);
        foreach (var mr in module.GetMemberReferences())
        {
            FixAudioCatType(mr.DeclaringType);
            if (mr is MethodReference mref)
            {
                FixAudioCatType(mref.ReturnType);
                foreach (var p in mref.Parameters) FixAudioCatType(p.ParameterType);
            }
            else if (mr is FieldReference fref) FixAudioCatType(fref.FieldType);
        }
        foreach (var t in module.GetTypes())
        {
            foreach (var f in t.Fields) FixAudioCatType(f.FieldType);
            foreach (var m in t.Methods)
            {
                FixAudioCatType(m.ReturnType);
                foreach (var p in m.Parameters) FixAudioCatType(p.ParameterType);
                if (!m.HasBody) continue;
                foreach (var v in m.Body.Variables) FixAudioCatType(v.VariableType);
                var mil = m.Body.Instructions;
                for (int i = 0; i < mil.Count; i++)
                {
                    if (mil[i].Operand is MethodReference mmr &&
                        mmr.DeclaringType?.FullName == audioCatName &&
                        mmr.Name == "SetVolume" &&
                        mil[i].OpCode == OpCodes.Callvirt)
                    {
                        mil[i].OpCode = OpCodes.Call;
                        for (int j = i - 1; j >= Math.Max(0, i - 4); j--)
                        {
                            if (mil[j].OpCode == OpCodes.Ldfld && mil[j].Operand is FieldReference fr && fr.FieldType.FullName == audioCatName)
                            {
                                mil[j].OpCode = OpCodes.Ldflda;
                                break;
                            }
                        }
                        mgPatches++;
                    }
                }
            }
        }

        // Update TargetFrameworkAttribute & strip Android-only attributes
        foreach (var attr in asm.CustomAttributes)
        {
            if (attr.AttributeType.FullName == "System.Runtime.Versioning.TargetFrameworkAttribute" &&
                attr.ConstructorArguments.Count > 0 &&
                attr.ConstructorArguments[0].Value is string tfm &&
                tfm.Contains("android", StringComparison.OrdinalIgnoreCase))
            {
                attr.ConstructorArguments[0] = new CustomAttributeArgument(
                    attr.ConstructorArguments[0].Type,
                    ".NETCoreApp,Version=v8.0");
            }
        }

        StripAndroidAttributes(asm.CustomAttributes);
        foreach (var type in module.GetTypes())
        {
            StripAndroidAttributes(type.CustomAttributes);
            foreach (var m in type.Methods) StripAndroidAttributes(m.CustomAttributes);
            foreach (var f in type.Fields) StripAndroidAttributes(f.CustomAttributes);
        }

        asm.Write(outputDllPath);
        return (rewrittenRefs, mgPatches);
    }

    private static void StripAndroidAttributes(Mono.Collections.Generic.Collection<CustomAttribute> attrs)
    {
        for (int i = attrs.Count - 1; i >= 0; i--)
        {
            string ns = attrs[i].AttributeType.Namespace;
            if (AndroidAttributeNamespaces.Any(a => ns.StartsWith(a, StringComparison.Ordinal)))
                attrs.RemoveAt(i);
        }
    }

    /// <summary>
    /// Resolves companion assemblies (like MonoGame.Framework) by simple filename across search directories
    /// regardless of AssemblyVersion differences (e.g. Android MonoGame 3.8.1 vs iOS 3.8.2.1105).
    /// </summary>
    private sealed class VersionTolerantAssemblyResolver : DefaultAssemblyResolver
    {
        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            try
            {
                return base.Resolve(name, parameters);
            }
            catch (AssemblyResolutionException)
            {
                foreach (string dir in GetSearchDirectories())
                {
                    string candidate = Path.Combine(dir, name.Name + ".dll");
                    if (File.Exists(candidate))
                    {
                        return AssemblyDefinition.ReadAssembly(candidate, new ReaderParameters
                        {
                            ReadWrite = false,
                            InMemory = true,
                            AssemblyResolver = this
                        });
                    }
                }
                throw;
            }
        }
    }
}
