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

        int patched = 0;
        foreach (var t in module.GetTypes())
        {
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var ins in m.Body.Instructions)
                {
                    if (ins.Operand is MethodReference mr)
                    {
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

                // Match already-loaded assemblies by simple name (handles XNB Version=1.0.0.0 vs 1.6.15.3)
                foreach (var loaded in AssemblyLoadContext.Default.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }

                if (name.Equals("StardewValley", StringComparison.OrdinalIgnoreCase) && File.Exists(gameDllPath))
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(gameDllPath);

                string candidate = Path.Combine(gameDataDir, name + ".dll");
                if (File.Exists(candidate))
                {
                    HostLogger.Log($"[DefaultALC] Resolving {name} -> {candidate}");
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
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
