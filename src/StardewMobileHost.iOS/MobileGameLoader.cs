using System.Reflection;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace StardewMobileHost.iOS;

/// <summary>
/// Dynamic AssemblyLoadContext for loading rewritten mobile StardewValley.Mobile.iOS.dll
/// and companion assemblies (xTile, StardewValley.GameData, Lidgren.Network, SMAPI)
/// directly from Documents/GameData/ at runtime.
/// </summary>
internal sealed class MobileGameLoadContext : AssemblyLoadContext
{
    private readonly string _gameDataDir;
    private readonly Assembly _shimAssembly;

    public MobileGameLoadContext(string gameDataDir) : base("StardewMobileGame", isCollectible: false)
    {
        _gameDataDir = gameDataDir;
        _shimAssembly = typeof(StardewMobile.AndroidShim.IosMobilePlatformBridge).Assembly;
    }

    /// <summary>
    /// Automatically applies any newly discovered MonoGame 3.8.2 compat patches in-place on-device
    /// so the user doesn't need to re-import the 350MB GameData.zip after host updates.
    /// </summary>
    public static void EnsureRuntimeCompatPatches(string dllPath, string gameDataDir)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(gameDataDir);
        string? hostDir = Path.GetDirectoryName(typeof(StardewMobile.AndroidShim.IosMobilePlatformBridge).Assembly.Location);
        if (!string.IsNullOrEmpty(hostDir)) resolver.AddSearchDirectory(hostDir);
        string? mgDir = Path.GetDirectoryName(typeof(Microsoft.Xna.Framework.Game).Assembly.Location);
        if (!string.IsNullOrEmpty(mgDir)) resolver.AddSearchDirectory(mgDir);

        using var asm = AssemblyDefinition.ReadAssembly(dllPath, new ReaderParameters
        {
            ReadWrite = false,
            InMemory = true,
            AssemblyResolver = resolver
        });
        var module = asm.MainModule;
        var shimRef = module.AssemblyReferences.FirstOrDefault(r =>
            string.Equals(r.Name, "StardewMobile.AndroidShim", StringComparison.OrdinalIgnoreCase));
        if (shimRef == null) return;

        var compatType = new TypeReference("StardewMobile.AndroidShim", "MonoGameCompatShim", module, shimRef);
        var ehType = module.ImportReference(typeof(EventHandler<EventArgs>));

        var addExiting = new MethodReference("AddExiting", module.TypeSystem.Void, compatType);
        addExiting.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        addExiting.Parameters.Add(new ParameterDefinition(ehType));

        var removeExiting = new MethodReference("RemoveExiting", module.TypeSystem.Void, compatType);
        removeExiting.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        removeExiting.Parameters.Add(new ParameterDefinition(ehType));

        var safeAudioUpdate = new MethodReference("SafeAudioEngineUpdate", module.TypeSystem.Void, compatType);
        safeAudioUpdate.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));

        var safeCuePlay = new MethodReference("SafeCuePlay", module.TypeSystem.Void, compatType);
        safeCuePlay.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));

        var safePlayCue = new MethodReference("SafePlayCue", module.TypeSystem.Void, compatType);
        safePlayCue.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        safePlayCue.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        int patched = 0;

        // 1. Fix AudioCategory ValueType vs ReferenceType mismatch (Stardew fork = class, MonoGame.iOS 3.8.2 = struct)
        const string audioCatName = "Microsoft.Xna.Framework.Audio.AudioCategory";
        void FixAudioCatType(TypeReference? tr)
        {
            if (tr != null && tr.FullName == audioCatName && !tr.IsValueType)
            {
                tr.IsValueType = true;
                patched++;
            }
        }

        foreach (var tr in module.GetTypeReferences())
            FixAudioCatType(tr);

        foreach (var mr in module.GetMemberReferences())
        {
            FixAudioCatType(mr.DeclaringType);
            if (mr is MethodReference mref)
            {
                FixAudioCatType(mref.ReturnType);
                foreach (var p in mref.Parameters) FixAudioCatType(p.ParameterType);
            }
            else if (mr is FieldReference fref)
            {
                FixAudioCatType(fref.FieldType);
            }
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

                var il = m.Body.Instructions;
                for (int i = 0; i < il.Count; i++)
                {
                    var ins = il[i];
                    if (ins.Operand is MethodReference mr)
                    {
                        FixAudioCatType(mr.DeclaringType);
                        FixAudioCatType(mr.ReturnType);
                        foreach (var p in mr.Parameters) FixAudioCatType(p.ParameterType);

                        string fn = $"{mr.DeclaringType?.FullName}::{mr.Name}";
                        if (fn == "Microsoft.Xna.Framework.Game::add_Exiting")
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = addExiting;
                            patched++;
                        }
                        else if (fn == "Microsoft.Xna.Framework.Game::remove_Exiting")
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = removeExiting;
                            patched++;
                        }
                        else if (fn == "Microsoft.Xna.Framework.Audio.AudioEngine::Update")
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = safeAudioUpdate;
                            patched++;
                        }
                        else if (fn == "Microsoft.Xna.Framework.Audio.Cue::Play" && mr.Parameters.Count == 0)
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = safeCuePlay;
                            patched++;
                        }
                        else if (fn == "Microsoft.Xna.Framework.Audio.SoundBank::PlayCue" && mr.Parameters.Count == 1)
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = safePlayCue;
                            patched++;
                        }
                        else if (fn == "Microsoft.Xna.Framework.Audio.AudioCategory::SetVolume" && ins.OpCode == OpCodes.Callvirt)
                        {
                            // Calling method on struct AudioCategory requires ldflda + call (not ldfld + callvirt)
                            ins.OpCode = OpCodes.Call;
                            for (int j = i - 1; j >= Math.Max(0, i - 4); j--)
                            {
                                if (il[j].OpCode == OpCodes.Ldfld && il[j].Operand is FieldReference fr && fr.FieldType.FullName == audioCatName)
                                {
                                    il[j].OpCode = OpCodes.Ldflda;
                                    break;
                                }
                            }
                            patched++;
                        }
                    }
                    else if (ins.Operand is FieldReference fr)
                    {
                        FixAudioCatType(fr.FieldType);
                    }
                }
            }
        }

        if (patched > 0)
        {
            string tmpPath = dllPath + ".patched.tmp";
            asm.Write(tmpPath);
            File.Move(tmpPath, dllPath, overwrite: true);
            HostLogger.Log($"[AutoPatch] Applied {patched} MonoGame 3.8.2 compat patch(es) in-place.");
        }
    }

    /// <summary>
    /// Patches smapi-internal/0Harmony.dll in-place on-device so HarmonyLib.PatchTools.DetourMethod
    /// routes through StardewMobile.AndroidShim.IosHarmonyBridge -> Native/HarmonyEngine.m (0% JIT).
    /// </summary>
    public static void EnsureHarmonyPatched(string gameDataDir)
    {
        string harmonyPath = Path.Combine(gameDataDir, "smapi-internal", "0Harmony.dll");
        if (!File.Exists(harmonyPath)) return;

        try
        {
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.Combine(gameDataDir, "smapi-internal"));
            resolver.AddSearchDirectory(gameDataDir);
            string? hostDir = Path.GetDirectoryName(typeof(StardewMobile.AndroidShim.IosHarmonyBridge).Assembly.Location);
            if (!string.IsNullOrEmpty(hostDir)) resolver.AddSearchDirectory(hostDir);

            using var asm = AssemblyDefinition.ReadAssembly(harmonyPath, new ReaderParameters
            {
                ReadWrite = false,
                InMemory = true,
                AssemblyResolver = resolver
            });

            var module = asm.MainModule;
            var patchTools = module.GetType("HarmonyLib.PatchTools");
            var detourMethod = patchTools?.Methods.FirstOrDefault(m =>
                m.Name == "DetourMethod" && m.Parameters.Count == 2);
            if (detourMethod == null || !detourMethod.HasBody) return;

            // Already patched?
            if (detourMethod.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr &&
                    mr.DeclaringType?.FullName == "StardewMobile.AndroidShim.IosHarmonyBridge"))
            {
                return;
            }

            var shimAsmName = typeof(StardewMobile.AndroidShim.IosHarmonyBridge).Assembly.GetName();
            var shimRef = module.AssemblyReferences.FirstOrDefault(r =>
                string.Equals(r.Name, shimAsmName.Name, StringComparison.OrdinalIgnoreCase));
            if (shimRef == null)
            {
                shimRef = new AssemblyNameReference(shimAsmName.Name ?? "StardewMobile.AndroidShim", shimAsmName.Version ?? new Version(1, 0, 0, 0));
                module.AssemblyReferences.Add(shimRef);
            }

            var bridgeType = new TypeReference("StardewMobile.AndroidShim", "IosHarmonyBridge", module, shimRef);
            var methodBaseType = detourMethod.Parameters[0].ParameterType;
            var targetDetour = new MethodReference("DetourMethod", module.TypeSystem.Void, bridgeType);
            targetDetour.Parameters.Add(new ParameterDefinition(methodBaseType));
            targetDetour.Parameters.Add(new ParameterDefinition(methodBaseType));

            detourMethod.Body.ExceptionHandlers.Clear();
            detourMethod.Body.Variables.Clear();
            detourMethod.Body.Instructions.Clear();
            var il = detourMethod.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Call, targetDetour));
            il.Append(il.Create(OpCodes.Ret));

            // Also neutralize AccessTools.Identifiable(MethodInfo) -> return arg0 (avoids MonoMod MacOSSystem NotImplementedException)
            var accessTools = module.GetType("HarmonyLib.AccessTools");
            if (accessTools != null)
            {
                foreach (var m in accessTools.Methods.Where(x => x.Name == "Identifiable" && x.HasBody))
                {
                    m.Body.ExceptionHandlers.Clear();
                    m.Body.Variables.Clear();
                    m.Body.Instructions.Clear();
                    var ail = m.Body.GetILProcessor();
                    ail.Append(ail.Create(OpCodes.Ldarg_0));
                    ail.Append(ail.Create(OpCodes.Ret));
                }
            }

            string tmpPath = harmonyPath + ".patched.tmp";
            asm.Write(tmpPath);
            File.Move(tmpPath, harmonyPath, overwrite: true);
            HostLogger.Log("[AutoPatch] Patched 0Harmony.dll PatchTools.DetourMethod -> IosHarmonyBridge (0% JIT).");
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[AutoPatch] Failed to patch 0Harmony.dll: {ex}");
        }
    }

    private static bool _defaultHooksRegistered;

    /// <summary>
    /// Registers GameData/*.dll and AndroidShim resolution directly on AssemblyLoadContext.Default
    /// so MonoGame's ContentTypeReaderManager (Type.GetType), XmlSerializer, and SMAPI can resolve
    /// StardewValley.GameData, xTile, BmFont, and StardewValley types cleanly.
    /// </summary>
    public static Assembly LoadIntoDefaultContext(string gameDllPath, string gameDataDir)
    {
        var shimAssembly = typeof(StardewMobile.AndroidShim.IosMobilePlatformBridge).Assembly;
        if (!_defaultHooksRegistered)
        {
            _defaultHooksRegistered = true;
            Assembly? ResolveName(AssemblyName assemblyName)
            {
                string? name = assemblyName.Name;
                if (string.IsNullOrEmpty(name)) return null;

                if (name.Equals("Mono.Android", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Mono.Android.Export", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Java.Interop", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("_Microsoft.Android.Resource.Designer", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("StardewMobile.AndroidShim", StringComparison.OrdinalIgnoreCase))
                {
                    return shimAssembly;
                }

                // Match already-loaded assemblies by simple name (keeps host SkiaSharp/MonoGame/Cecil/Shim)
                foreach (var loaded in AssemblyLoadContext.Default.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }

                if ((name.Equals("StardewValley", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Stardew Valley", StringComparison.OrdinalIgnoreCase)) && File.Exists(gameDllPath))
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(gameDllPath);

                string candidate = Path.Combine(gameDataDir, name + ".dll");
                if (File.Exists(candidate))
                {
                    HostLogger.Log($"[DefaultALC] Resolving {name} -> {candidate}");
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
                }

                string smapiInternalCandidate = Path.Combine(gameDataDir, "smapi-internal", name + ".dll");
                if (File.Exists(smapiInternalCandidate))
                {
                    HostLogger.Log($"[DefaultALC] Resolving {name} -> {smapiInternalCandidate}");
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(smapiInternalCandidate);
                }
                return null;
            }

            AssemblyLoadContext.Default.Resolving += (_, asmName) => ResolveName(asmName);
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) => ResolveName(new AssemblyName(args.Name));
        }

        // Pre-load companion DLLs into Default ALC so MonoGame ContentTypeReaderManager finds them immediately
        foreach (string companion in new[]
        {
            "StardewValley.GameData.dll",
            "xTile.dll",
            "BmFont.dll",
            "Lidgren.Network.dll",
            "System.Data.HashFunction.Interfaces.dll",
            "System.Data.HashFunction.Core.dll",
            "System.Data.HashFunction.xxHash.dll"
        })
        {
            string p = Path.Combine(gameDataDir, companion);
            if (File.Exists(p))
            {
                try
                {
                    AssemblyLoadContext.Default.LoadFromAssemblyPath(p);
                    HostLogger.Log($"[DefaultALC] Pre-loaded {companion}");
                }
                catch (Exception ex)
                {
                    HostLogger.Log($"[DefaultALC] Pre-load {companion} skipped: {ex.Message}");
                }
            }
        }

        return AssemblyLoadContext.Default.LoadFromAssemblyPath(gameDllPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        string? name = assemblyName.Name;
        if (string.IsNullOrEmpty(name))
            return null;

        // Redirect any residual Android runtime requests straight into our iOS shim
        if (name.Equals("Mono.Android", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Mono.Android.Export", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Java.Interop", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("_Microsoft.Android.Resource.Designer", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("StardewMobile.AndroidShim", StringComparison.OrdinalIgnoreCase))
        {
            return _shimAssembly;
        }

        // Load rewritten game/mod assemblies from Documents/GameData/
        string candidate = Path.Combine(_gameDataDir, name + ".dll");
        if (File.Exists(candidate))
        {
            HostLogger.Log($"[ALC] Loading {candidate}");
            return LoadFromAssemblyPath(candidate);
        }

        // Fallback to host bundled MonoGame / SkiaSharp / Maui / BCL assemblies
        return null;
    }

    public (bool Loaded, string Summary) TryProbeMobileAssembly(string dllPath)
    {
        if (!File.Exists(dllPath))
            return (false, "StardewValley.Mobile.iOS.dll not found");

        try
        {
            var asm = LoadFromAssemblyPath(dllPath);
            var game1 = asm.GetType("StardewValley.Game1", throwOnError: false);
            return (true, $"Loaded {asm.GetName().Name} v{asm.GetName().Version} (Game1={(game1 != null ? "OK" : "missing")})");
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[ALC] Probe error: {ex}");
            return (false, $"Load error: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
