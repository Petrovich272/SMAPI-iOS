using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using StardewMobile.AndroidShim;

namespace StardewMobileHost.iOS;

/// <summary>
/// Managed P/Invoke bridge into Native/HarmonyEngine.m (0% JIT Mono 10.0.0 Interpreter detours).
/// Wires StardewMobile.AndroidShim.IosHarmonyBridge so patched 0Harmony.dll routes every
/// Harmony.Patch() detour straight through MINT_TIER_ENTER_METHOD without RX memory writes.
/// </summary>
internal static class HarmonyNativeBridge
{
    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_is_enabled")]
    private static extern int NativeIsEnabled();

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_get_detour_count")]
    private static extern int NativeGetDetourCount();

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_get_interp_opt")]
    private static extern int NativeGetInterpOpt(out int before, out int after);

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_detour")]
    private static extern int NativeDetour(IntPtr origMethod, IntPtr replMethod);

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_undetour")]
    private static extern int NativeUndetour(IntPtr origMethod);

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_last_error")]
    private static extern IntPtr NativeLastError();

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_allow_method")]
    private static extern void NativeAllowMethod(IntPtr monoMethod);

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_allow_field")]
    private static extern void NativeAllowField(IntPtr monoField);

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_set_log_path")]
    private static extern void NativeSetLogPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    private static readonly FieldInfo? DynamicMethodHandleField =
        typeof(DynamicMethod).GetField("_mhandle", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? typeof(DynamicMethod).GetField("mhandle", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly MethodInfo? DynamicMethodCreateDynMethod =
        typeof(DynamicMethod).GetMethod("CreateDynMethod", BindingFlags.Instance | BindingFlags.NonPublic);

    // Keep generated replacement MethodBase instances rooted so GC never collects their dynamic assemblies
    private static readonly List<MethodBase> RootedReplacements = new();

    public static bool IsReady { get; private set; }
    public static string StatusSummary { get; private set; } = "Not initialized";
    public static int ActiveDetourCount => IsReady ? NativeGetDetourCount() : 0;

    public static void InitializeAndSelfTest()
    {
        try
        {
            // Force MonoMod DMD to use DMDCecilGenerator (emits clean Assembly.Load RuntimeMethodInfo)
            Environment.SetEnvironmentVariable("MONOMOD_DMDType", "cecil");
            Environment.SetEnvironmentVariable("MONOMOD_DMD_TYPE", "cecil");
            AppContext.SetData("MonoMod.DMDType", "cecil");

            if (!string.IsNullOrEmpty(HostLogger.LogPath))
                NativeSetLogPath(HostLogger.LogPath);

            int curOpt = NativeGetInterpOpt(out int beforeOpt, out int afterOpt);
            HostLogger.Log($"[HarmonyEngine] Native 0% JIT engine loaded (interp_opt: 0x{beforeOpt:X} -> 0x{afterOpt:X}, cur=0x{curOpt:X})");

            // Wire managed shim hooks
            IosHarmonyBridge.OnDetourMethod = DetourMethod;
            IosHarmonyBridge.OnUndetourMethod = UndetourMethod;
            IosHarmonyBridge.OnAllowMethod = AllowMethod;
            IosHarmonyBridge.OnAllowField = AllowField;

            // Run live 0% JIT detour self-test BEFORE booting SMAPI!
            int beforeVal = SelfTestTarget(10);
            var orig = typeof(HarmonyNativeBridge).GetMethod(nameof(SelfTestTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
            var repl = typeof(HarmonyNativeBridge).GetMethod(nameof(SelfTestReplacement), BindingFlags.Static | BindingFlags.NonPublic)!;

            int rc = NativeDetour(GetMethodPointer(orig), GetMethodPointer(repl));
            int afterVal = SelfTestTarget(10);
            int unRc = NativeUndetour(GetMethodPointer(orig));
            int restoredVal = SelfTestTarget(10);

            if (rc == 0 && beforeVal == 42 && afterVal == 1337 && unRc == 0 && restoredVal == 42)
            {
                IsReady = true;
                StatusSummary = "0% JIT READY (Self-Test PASSED)";
                HostLogger.Log($"[HarmonyEngine] Self-Test PASSED! ({beforeVal} -> {afterVal} -> {restoredVal})");
            }
            else
            {
                string err = GetLastErrorString();
                IsReady = false;
                StatusSummary = $"FAILED (rc={rc}, {beforeVal}->{afterVal}->{restoredVal}: {err})";
                HostLogger.Log($"[HarmonyEngine] Self-Test FAILED: {StatusSummary}");
            }
        }
        catch (Exception ex)
        {
            IsReady = false;
            StatusSummary = $"ERROR: {ex.GetType().Name}: {ex.Message}";
            HostLogger.Log($"[HarmonyEngine] Init exception: {ex}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SelfTestTarget(int x) => x + 32;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SelfTestReplacement(int x) => x + 1327;

    private static IntPtr GetMethodPointer(MethodBase method)
    {
        if (method is DynamicMethod dm)
        {
            // Ensure Mono has created the underlying MonoMethod* for DynamicMethod
            try { DynamicMethodCreateDynMethod?.Invoke(dm, null); } catch { }
            if (DynamicMethodHandleField?.GetValue(dm) is RuntimeMethodHandle rmh && rmh.Value != IntPtr.Zero)
                return rmh.Value;
            if (DynamicMethodHandleField?.GetValue(dm) is IntPtr ptr && ptr != IntPtr.Zero)
                return ptr;
        }
        return method.MethodHandle.Value;
    }

    private static void PrepareManagedBeforeDetour(MethodBase method)
    {
        try
        {
            var decl = method.DeclaringType;
            if (decl != null && !decl.ContainsGenericParameters)
                RuntimeHelpers.RunClassConstructor(decl.TypeHandle);
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[HarmonyEngine] RunClassConstructor({method.DeclaringType?.Name}) note: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            if (method is not DynamicMethod && !method.ContainsGenericParameters &&
                (method.DeclaringType == null || !method.DeclaringType.ContainsGenericParameters))
            {
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
            }
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[HarmonyEngine] PrepareMethod({method.DeclaringType?.Name}.{method.Name}) note: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static bool TryDirectDetour(MethodBase original, MethodBase replacement)
    {
        if (!IsReady) return false;
        PrepareManagedBeforeDetour(original);
        PrepareManagedBeforeDetour(replacement);
        IntPtr origPtr = GetMethodPointer(original);
        IntPtr replPtr = GetMethodPointer(replacement);
        if (origPtr == IntPtr.Zero || replPtr == IntPtr.Zero) return false;
        lock (RootedReplacements)
            RootedReplacements.Add(replacement);
        int rc = NativeDetour(origPtr, replPtr);
        if (rc != 0)
        {
            HostLogger.Log($"[HarmonyEngine] DirectDetour failed (rc={rc}) for {original.DeclaringType?.Name}.{original.Name}: {GetLastErrorString()}");
            return false;
        }
        return true;
    }

    private static void DetourMethod(MethodBase original, MethodBase replacement)
    {
        if (!IsReady)
            throw new PlatformNotSupportedException($"0% JIT Harmony engine not ready: {StatusSummary}");

        // CRITICAL: Run declaring type .cctors & PrepareMethod in normal managed C# BEFORE P/Invoke!
        // Otherwise mono_interp_transform_method inside NativeDetour invokes mono_runtime_class_init_full
        // for uninitialized types (e.g. StardewValley.Utility..cctor) inside an unbalanced GC-unsafe P/Invoke frame.
        PrepareManagedBeforeDetour(original);
        PrepareManagedBeforeDetour(replacement);

        IntPtr origPtr = GetMethodPointer(original);
        IntPtr replPtr = GetMethodPointer(replacement);
        if (origPtr == IntPtr.Zero || replPtr == IntPtr.Zero)
            throw new InvalidOperationException($"Null MonoMethod* handle for {original.DeclaringType?.FullName}.{original.Name}");

        lock (RootedReplacements)
            RootedReplacements.Add(replacement);

        HostLogger.Log($"[HarmonyEngine] Detouring {original.DeclaringType?.FullName}.{original.Name}...");
        int rc = NativeDetour(origPtr, replPtr);
        if (rc != 0)
        {
            string err = GetLastErrorString();
            HostLogger.Log($"[HarmonyEngine] Detour FAILED (rc={rc}) for {original.DeclaringType?.FullName}.{original.Name}: {err}");
            throw new InvalidOperationException($"smapi_ios_harmony_detour failed (rc={rc}): {err}");
        }
        HostLogger.Log($"[HarmonyEngine] Detour OK ({original.DeclaringType?.Name}.{original.Name}, total={NativeGetDetourCount()})");
    }

    private static void UndetourMethod(MethodBase original)
    {
        if (!IsReady) return;
        IntPtr origPtr = GetMethodPointer(original);
        if (origPtr != IntPtr.Zero)
            NativeUndetour(origPtr);
    }

    private static void AllowMethod(MethodBase method)
    {
        if (!IsReady) return;
        IntPtr ptr = GetMethodPointer(method);
        if (ptr != IntPtr.Zero)
            NativeAllowMethod(ptr);
    }

    private static void AllowField(FieldInfo field)
    {
        if (!IsReady) return;
        IntPtr ptr = field.FieldHandle.Value;
        if (ptr != IntPtr.Zero)
            NativeAllowField(ptr);
    }

    private static string GetLastErrorString()
    {
        IntPtr p = NativeLastError();
        return p != IntPtr.Zero ? Marshal.PtrToStringUTF8(p) ?? "" : "";
    }
}
