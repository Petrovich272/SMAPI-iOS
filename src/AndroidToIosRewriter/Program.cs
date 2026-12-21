using System.Reflection;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace AndroidToIosRewriter;

public sealed record RewriteReport(
    string InputAssembly,
    string OutputAssembly,
    int RewrittenAssemblyRefs,
    int StrippedAndroidAttributes,
    int MonoGameCompatPatches,
    int ContentRootPatches,
    List<string> BridgedTypes,
    List<string> MissingShimTypes,
    List<string> MissingShimMembers);

public static class AndroidAssemblyRewriter
{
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

    public static RewriteReport Rewrite(string inputDllPath, string outputDllPath, Assembly? shimAssembly = null)
    {
        shimAssembly ??= typeof(StardewMobile.AndroidShim.IosMobilePlatformBridge).Assembly;
        var shimName = shimAssembly.GetName();
        var shimRef = new AssemblyNameReference(shimName.Name ?? "StardewMobile.AndroidShim", shimName.Version ?? new Version(1, 0, 0, 0));

        var resolver = new DefaultAssemblyResolver();
        string? inputDir = Path.GetDirectoryName(Path.GetFullPath(inputDllPath));
        if (!string.IsNullOrEmpty(inputDir))
            resolver.AddSearchDirectory(inputDir);
        string? shimDir = Path.GetDirectoryName(shimAssembly.Location);
        if (!string.IsNullOrEmpty(shimDir))
            resolver.AddSearchDirectory(shimDir);

        var readerParams = new ReaderParameters { ReadWrite = false, InMemory = true, AssemblyResolver = resolver };
        using var asm = AssemblyDefinition.ReadAssembly(inputDllPath, readerParams);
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

        // Redirect Android-only MonoGame type Microsoft.Xna.Framework.AndroidGameActivity -> Shim
        if (existingShimRef != null)
        {
            foreach (var tr in module.GetTypeReferences())
            {
                if (tr.FullName == "Microsoft.Xna.Framework.AndroidGameActivity")
                    tr.Scope = existingShimRef;
            }
        }

        // Align MonoGame.Framework AssemblyRef version with NuGet MonoGame.Framework.iOS 3.8.2.1105
        var mgRef = module.AssemblyReferences.FirstOrDefault(r =>
            string.Equals(r.Name, "MonoGame.Framework", StringComparison.OrdinalIgnoreCase));
        if (mgRef != null)
        {
            mgRef.Version = new Version(3, 8, 2, 1105);
        }

        // Rewrite the 7 Android/Stardew-custom MonoGame members + Content.RootDirectory -> iOS Documents/GameData/Content
        int mgCompatPatches = 0;
        int contentRootPatches = 0;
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
                                    ins.OpCode = OpCodes.Call;
                                    ins.Operand = getActivityMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.Game::add_Exiting":
                                    ins.OpCode = OpCodes.Call;
                                    ins.Operand = addExitingMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.Game::remove_Exiting":
                                    ins.OpCode = OpCodes.Call;
                                    ins.Operand = removeExitingMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.GameWindow::add_TextInput":
                                    ins.OpCode = OpCodes.Call;
                                    ins.Operand = addTextInputMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.GameWindow::remove_TextInput":
                                    ins.OpCode = OpCodes.Call;
                                    ins.Operand = removeTextInputMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.Graphics.Texture2D::get_ActualWidth" when texWidthMethod != null:
                                    ins.Operand = texWidthMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.Graphics.Texture2D::get_ActualHeight" when texHeightMethod != null:
                                    ins.Operand = texHeightMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.Graphics.Texture2D::SetImageSize":
                                    ins.OpCode = OpCodes.Call;
                                    ins.Operand = setImageSizeMethod;
                                    mgCompatPatches++;
                                    break;
                                case "Microsoft.Xna.Framework.Content.ContentManager::set_RootDirectory":
                                    if (i > 0 && il[i - 1].OpCode == OpCodes.Ldstr &&
                                        string.Equals(il[i - 1].Operand as string, "Content", StringComparison.OrdinalIgnoreCase))
                                    {
                                        il[i - 1].OpCode = OpCodes.Call;
                                        il[i - 1].Operand = getContentDirMethod;
                                        contentRootPatches++;
                                    }
                                    break;
                            }
                        }
                        else if (ins.Operand is FieldReference fr &&
                                 fr.DeclaringType?.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch" &&
                                 fr.Name == "TextureTuckAmount")
                        {
                            ins.Operand = textureTuckField;
                            mgCompatPatches++;
                        }
                    }
                }
            }
        }

        // Fix AudioCategory ValueType vs ReferenceType mismatch (Stardew fork = class, MonoGame.iOS 3.8.2 = struct)
        const string audioCatName = "Microsoft.Xna.Framework.Audio.AudioCategory";
        void FixAudioCatType(TypeReference? tr)
        {
            if (tr != null && tr.FullName == audioCatName && !tr.IsValueType)
            {
                tr.IsValueType = true;
                mgCompatPatches++;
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
                        mgCompatPatches++;
                    }
                }
            }
        }

        // Update TargetFrameworkAttribute if targeting android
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

        // Strip Android-only metadata attributes on assembly, types, and methods
        int strippedAttrs = StripAndroidAttributes(asm.CustomAttributes);
        foreach (var type in module.GetTypes())
        {
            strippedAttrs += StripAndroidAttributes(type.CustomAttributes);
            foreach (var m in type.Methods)
                strippedAttrs += StripAndroidAttributes(m.CustomAttributes);
            foreach (var f in type.Fields)
                strippedAttrs += StripAndroidAttributes(f.CustomAttributes);
        }

        // Audit every TypeReference and MemberReference pointing into StardewMobile.AndroidShim
        var bridgedTypes = new SortedSet<string>(StringComparer.Ordinal);
        var missingTypes = new SortedSet<string>(StringComparer.Ordinal);
        var missingMembers = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var tr in module.GetTypeReferences())
        {
            if (tr.Scope is AssemblyNameReference scope &&
                string.Equals(scope.Name, shimRef.Name, StringComparison.OrdinalIgnoreCase))
            {
                string fullName = tr.FullName.Replace('/', '+');
                var resolved = shimAssembly.GetType(fullName, throwOnError: false);
                if (resolved != null)
                    bridgedTypes.Add(fullName);
                else
                    missingTypes.Add(fullName);
            }
        }

        foreach (var mr in module.GetMemberReferences())
        {
            if (mr.DeclaringType?.Scope is AssemblyNameReference scope &&
                string.Equals(scope.Name, shimRef.Name, StringComparison.OrdinalIgnoreCase))
            {
                string declName = mr.DeclaringType.FullName.Replace('/', '+');
                var resolvedType = shimAssembly.GetType(declName, throwOnError: false);
                if (resolvedType == null)
                {
                    missingMembers.Add($"{declName}::{mr.Name} ({mr.FullName})");
                    continue;
                }

                bool found = mr switch
                {
                    MethodReference methodRef when methodRef.Name == ".ctor" =>
                        resolvedType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                            .Any(c => c.GetParameters().Length == methodRef.Parameters.Count),
                    MethodReference methodRef =>
                        resolvedType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                            .Any(m => m.Name == methodRef.Name && m.GetParameters().Length == methodRef.Parameters.Count),
                    FieldReference fieldRef =>
                        resolvedType.GetField(fieldRef.Name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) != null,
                    _ => true
                };

                if (!found)
                    missingMembers.Add($"{declName}::{mr.Name} ({mr.FullName})");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputDllPath))!);
        asm.Write(outputDllPath);

        return new RewriteReport(
            InputAssembly: inputDllPath,
            OutputAssembly: outputDllPath,
            RewrittenAssemblyRefs: rewrittenRefs,
            StrippedAndroidAttributes: strippedAttrs,
            MonoGameCompatPatches: mgCompatPatches,
            ContentRootPatches: contentRootPatches,
            BridgedTypes: bridgedTypes.ToList(),
            MissingShimTypes: missingTypes.ToList(),
            MissingShimMembers: missingMembers.ToList());
    }

    private static int StripAndroidAttributes(Mono.Collections.Generic.Collection<CustomAttribute> attrs)
    {
        int count = 0;
        for (int i = attrs.Count - 1; i >= 0; i--)
        {
            string ns = attrs[i].AttributeType.Namespace;
            if (AndroidAttributeNamespaces.Any(a => ns.StartsWith(a, StringComparison.Ordinal)))
            {
                attrs.RemoveAt(i);
                count++;
            }
        }
        return count;
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("Usage: AndroidToIosRewriter <input-StardewValley.dll> <output-StardewValley.Mobile.iOS.dll> [--report report.json]");
            return 1;
        }

        string input = args[0];
        string output = args[1];
        string? reportPath = null;
        for (int i = 2; i < args.Length - 1; i++)
        {
            if (args[i] == "--report") reportPath = args[i + 1];
        }

        var report = AndroidAssemblyRewriter.Rewrite(input, output);
        Console.WriteLine($"[OK] Rewrote {report.InputAssembly} -> {report.OutputAssembly}");
        Console.WriteLine($"  Rewritten AssemblyRefs   : {report.RewrittenAssemblyRefs}");
        Console.WriteLine($"  Stripped Android Attrs   : {report.StrippedAndroidAttributes}");
        Console.WriteLine($"  MonoGame Compat Patches  : {report.MonoGameCompatPatches}");
        Console.WriteLine($"  Content Root Patches     : {report.ContentRootPatches}");
        Console.WriteLine($"  Bridged Shim Types       : {report.BridgedTypes.Count}");
        Console.WriteLine($"  Missing Shim Types       : {report.MissingShimTypes.Count}");
        Console.WriteLine($"  Missing Shim Members     : {report.MissingShimMembers.Count}");

        if (report.MissingShimTypes.Count > 0)
        {
            Console.WriteLine("Missing types to implement in StardewMobile.AndroidShim:");
            foreach (var t in report.MissingShimTypes) Console.WriteLine($"  - {t}");
        }
        if (report.MissingShimMembers.Count > 0)
        {
            Console.WriteLine("Missing members to implement in StardewMobile.AndroidShim:");
            foreach (var m in report.MissingShimMembers) Console.WriteLine($"  - {m}");
        }

        if (reportPath != null)
        {
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"  Report written to: {reportPath}");
        }

        return 0;
    }
}
