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

    [DllImport("__Internal", EntryPoint = "smapi_ios_harmony_set_skip_visibility")]
    private static extern void NativeSetSkipVisibility(IntPtr monoMethod);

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

    // ECMA-335 CIL opcode lookup tables for scanning DMD replacement IL tokens before transform
    private static readonly OpCode[] SingleByteOpCodes = new OpCode[256];
    private static readonly OpCode[] MultiByteOpCodes = new OpCode[256];
    private static readonly HashSet<Type> WidenedTypes = new();

    static HarmonyNativeBridge()
    {
        foreach (var fi in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (fi.GetValue(null) is OpCode op)
            {
                ushort val = (ushort)op.Value;
                if (val < 0x100)
                    SingleByteOpCodes[val] = op;
                else if ((val & 0xFF00) == 0xFE00)
                    MultiByteOpCodes[val & 0xFF] = op;
            }
        }
    }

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

    /// <summary>
    /// Mono 10's class.c can_access_member() checks [IgnoresAccessChecksTo] for Private(1), Assembly(3),
    /// and FamORAssem(5), but omits it for Family(4, protected) and FamANDAssem(2, private protected).
    /// Before PrepareMethod / mono_interp_transform_method compiles a Harmony DMD<> wrapper, we:
    ///   1. Set skip_visibility on the replacement MonoMethod*;
    ///   2. Scan every method/field token referenced in the replacement's CIL body and widen Family/FamANDAssem;
    ///   3. Widen protected/private-protected members along original.DeclaringType's inheritance chain.
    /// </summary>
    private static void PrepareVisibilityBeforeTransform(MethodBase original, MethodBase replacement)
    {
        IntPtr replPtr = GetMethodPointer(replacement);
        if (replPtr != IntPtr.Zero)
            NativeSetSkipVisibility(replPtr);

        AllowMethod(original);
        WidenTypeHierarchy(original.DeclaringType);

        try
        {
            var body = replacement.GetMethodBody();
            byte[]? il = body?.GetILAsByteArray();
            if (il == null || il.Length == 0)
                return;

            Module module = replacement.Module;
            Type[]? typeGenArgs = replacement.DeclaringType is { IsGenericType: true } dt
                ? dt.GetGenericArguments()
                : null;
            Type[]? methodGenArgs = replacement is MethodInfo mi && mi.IsGenericMethod
                ? mi.GetGenericArguments()
                : null;

            int pos = 0;
            while (pos < il.Length)
            {
                byte b = il[pos++];
                OpCode op;
                if (b == 0xFE)
                {
                    if (pos >= il.Length) break;
                    op = MultiByteOpCodes[il[pos++]];
                }
                else
                {
                    op = SingleByteOpCodes[b];
                }

                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        pos += 1;
                        break;
                    case OperandType.InlineVar:
                        pos += 2;
                        break;
                    case OperandType.InlineBrTarget:
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR:
                    case OperandType.InlineString:
                    case OperandType.InlineSig:
                    case OperandType.InlineType:
                        pos += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        pos += 8;
                        break;
                    case OperandType.InlineSwitch:
                        if (pos + 4 > il.Length) { pos = il.Length; break; }
                        int count = BitConverter.ToInt32(il, pos);
                        pos += 4 + (count > 0 ? count * 4 : 0);
                        break;
                    case OperandType.InlineMethod:
                        if (pos + 4 > il.Length) { pos = il.Length; break; }
                        int mToken = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        TryAllowToken(module, mToken, typeGenArgs, methodGenArgs, isField: false, isAnyMember: false);
                        break;
                    case OperandType.InlineField:
                        if (pos + 4 > il.Length) { pos = il.Length; break; }
                        int fToken = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        TryAllowToken(module, fToken, typeGenArgs, methodGenArgs, isField: true, isAnyMember: false);
                        break;
                    case OperandType.InlineTok:
                        if (pos + 4 > il.Length) { pos = il.Length; break; }
                        int tToken = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        TryAllowToken(module, tToken, typeGenArgs, methodGenArgs, isField: false, isAnyMember: true);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            HostLogger.Log($"[HarmonyEngine] Visibility scan note for {original.DeclaringType?.Name}.{original.Name}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void TryAllowToken(Module module, int token, Type[]? typeGenArgs, Type[]? methodGenArgs, bool isField, bool isAnyMember)
    {
        try
        {
            if (isAnyMember)
            {
                int table = (token >> 24) & 0xFF;
                if (table != 0x04 && table != 0x06 && table != 0x0A && table != 0x2B)
                    return;
                MemberInfo? member = module.ResolveMember(token, typeGenArgs, methodGenArgs);
                if (member is MethodBase mb)
                    AllowMethodDeep(mb);
                else if (member is FieldInfo fi)
                    AllowField(fi);
            }
            else if (isField)
            {
                FieldInfo? fi = module.ResolveField(token, typeGenArgs, methodGenArgs);
                if (fi != null)
                    AllowField(fi);
            }
            else
            {
                MethodBase? mb = module.ResolveMethod(token, typeGenArgs, methodGenArgs);
                if (mb != null)
                    AllowMethodDeep(mb);
            }
        }
        catch
        {
            // Ignore unresolvable generic/synthetic tokens
        }
    }

    private static void AllowMethodDeep(MethodBase mb)
    {
        if (mb.IsFamily || mb.IsFamilyAndAssembly)
            AllowMethod(mb);

        if (mb is MethodInfo mi)
        {
            if (mi.IsGenericMethod && !mi.IsGenericMethodDefinition)
            {
                try
                {
                    var def = mi.GetGenericMethodDefinition();
                    if (def.IsFamily || def.IsFamilyAndAssembly)
                        AllowMethod(def);
                }
                catch { }
            }

            try
            {
                var baseDef = mi.GetBaseDefinition();
                if (baseDef != mi && (baseDef.IsFamily || baseDef.IsFamilyAndAssembly))
                    AllowMethod(baseDef);
            }
            catch { }
        }
    }

    private static void WidenTypeHierarchy(Type? type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            lock (WidenedTypes)
            {
                if (!WidenedTypes.Add(cur))
                    continue;
            }
            try
            {
                foreach (var m in cur.GetMethods(flags))
                {
                    if (m.IsFamily || m.IsFamilyAndAssembly)
                        AllowMethod(m);
                }
                foreach (var c in cur.GetConstructors(flags))
                {
                    if (c.IsFamily || c.IsFamilyAndAssembly)
                        AllowMethod(c);
                }
                foreach (var f in cur.GetFields(flags))
                {
                    if (f.IsFamily || f.IsFamilyAndAssembly)
                        AllowField(f);
                }
            }
            catch { }
        }
    }

    public static bool TryDirectDetour(MethodBase original, MethodBase replacement)
    {
        if (!IsReady) return false;
        PrepareVisibilityBeforeTransform(original, replacement);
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

        // CRITICAL ORDER:
        // 1. Set skip_visibility on replacement + widen any Family(4)/FamANDAssem(2) methods/fields it calls
        //    BEFORE PrepareMethod/mono_interp_transform_method compiles replacement (otherwise Mono 10 emits
        //    MINT_THROW_METHOD_ACCESS_EXCEPTION on protected calls like GameLocation._updateAmbientLighting).
        // 2. Run declaring type .cctors & PrepareMethod in normal managed C# BEFORE P/Invoke.
        PrepareVisibilityBeforeTransform(original, replacement);
        PrepareManagedBeforeDetour(original);
        PrepareManagedBeforeDetour(replacement);

        IntPtr origPtr = GetMethodPointer(original);
        IntPtr replPtr = GetMethodPointer(replacement);
        if (origPtr == IntPtr.Zero || replPtr == IntPtr.Zero)
            throw new InvalidOperationException($"Null MonoMethod* handle for {original.DeclaringType?.FullName}.{original.Name}");

        lock (RootedReplacements)
            RootedReplacements.Add(replacement);

        int rc = NativeDetour(origPtr, replPtr);
        if (rc != 0)
        {
            string err = GetLastErrorString();
            HostLogger.Log($"[HarmonyEngine] Detour FAILED (rc={rc}) for {original.DeclaringType?.FullName}.{original.Name}: {err}");
            throw new InvalidOperationException($"smapi_ios_harmony_detour failed (rc={rc}): {err}");
        }
        int total = NativeGetDetourCount();
        if (total <= 10 || total % 25 == 0)
            HostLogger.Log($"[HarmonyEngine] Active detours: {total} (last: {original.DeclaringType?.Name}.{original.Name})");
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
