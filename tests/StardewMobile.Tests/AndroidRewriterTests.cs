using System.Runtime.Loader;
using AndroidToIosRewriter;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace StardewMobile.Tests;

public class AndroidRewriterTests
{
    [Fact]
    public void RewritesMockMonoAndroidAssembly_AndExecutesAgainstShim()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "sdv_rewriter_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string inputDll = Path.Combine(tempDir, "MockStardewAndroid.dll");
            string outputDll = Path.Combine(tempDir, "MockStardewIos.dll");

            // 1. Synthesize a mock Android assembly referencing Mono.Android types
            BuildSyntheticAndroidAssembly(inputDll);

            // 2. Run our Mono.Cecil Android -> iOS rewriter
            var report = AndroidAssemblyRewriter.Rewrite(inputDll, outputDll);

            Assert.Equal(1, report.RewrittenAssemblyRefs);
            Assert.Empty(report.MissingShimTypes);
            Assert.Empty(report.MissingShimMembers);
            Assert.Contains("Android.OS.Build", report.BridgedTypes);
            Assert.Contains("Android.Util.DisplayMetrics", report.BridgedTypes);

            // 3. Load rewritten assembly into a real .NET 8 AssemblyLoadContext and invoke it!
            var alc = new AssemblyLoadContext("RewrittenTest", isCollectible: true);
            try
            {
                using var fs = File.OpenRead(outputDll);
                var loaded = alc.LoadFromStream(fs);
                var probeType = loaded.GetType("MockStardew.PlatformProbe")!;
                Assert.NotNull(probeType);

                var mfg = (string)probeType.GetMethod("GetManufacturer")!.Invoke(null, null)!;
                Assert.Equal("Apple", mfg);

                var width = (int)probeType.GetMethod("GetScreenWidth")!.Invoke(null, null)!;
                Assert.True(width > 0);
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void BuildSyntheticAndroidAssembly(string path)
    {
        var asmName = new AssemblyNameDefinition("MockStardewAndroid", new Version(1, 6, 15, 0));
        using var asm = AssemblyDefinition.CreateAssembly(asmName, "MockStardewAndroid.dll", ModuleKind.Dll);
        var mod = asm.MainModule;

        var monoAndroidRef = new AssemblyNameReference("Mono.Android", new Version(0, 0, 0, 0));
        mod.AssemblyReferences.Add(monoAndroidRef);

        var buildTypeRef = new TypeReference("Android.OS", "Build", mod, monoAndroidRef);
        var getMfgRef = new MethodReference("get_Manufacturer", mod.TypeSystem.String, buildTypeRef);

        var metricsTypeRef = new TypeReference("Android.Util", "DisplayMetrics", mod, monoAndroidRef);
        var metricsCtorRef = new MethodReference(".ctor", mod.TypeSystem.Void, metricsTypeRef) { HasThis = true };
        var metricsGetWidthRef = new MethodReference("get_WidthPixels", mod.TypeSystem.Int32, metricsTypeRef) { HasThis = true };

        var probeType = new TypeDefinition(
            "MockStardew",
            "PlatformProbe",
            Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed,
            mod.TypeSystem.Object);
        mod.Types.Add(probeType);

        // public static string GetManufacturer() => Android.OS.Build.Manufacturer;
        var m1 = new MethodDefinition(
            "GetManufacturer",
            Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
            mod.TypeSystem.String);
        var il1 = m1.Body.GetILProcessor();
        il1.Emit(OpCodes.Call, getMfgRef);
        il1.Emit(OpCodes.Ret);
        probeType.Methods.Add(m1);

        // public static int GetScreenWidth() => new Android.Util.DisplayMetrics().WidthPixels;
        var m2 = new MethodDefinition(
            "GetScreenWidth",
            Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
            mod.TypeSystem.Int32);
        var il2 = m2.Body.GetILProcessor();
        il2.Emit(OpCodes.Newobj, metricsCtorRef);
        il2.Emit(OpCodes.Callvirt, metricsGetWidthRef);
        il2.Emit(OpCodes.Ret);
        probeType.Methods.Add(m2);

        asm.Write(path);
    }
}
