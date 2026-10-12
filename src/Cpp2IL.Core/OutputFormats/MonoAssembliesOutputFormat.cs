#nullable disable
using System;
using System.IO;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Mono;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Output format for Mono (managed / JIT) Unity games. Copies every managed assembly from
/// the game's Managed directory into the output folder, so they can be opened directly in a
/// mature decompiler such as ILSpy (<c>ilspycmd</c> / the ILSpy GUI).
/// </summary>
public class MonoAssembliesOutputFormat : Cpp2IlOutputFormat
{
    public override string OutputFormatId => "mono_assemblies";
    public override string OutputFormatName => "Mono Managed Assemblies (copy for ILSpy)";

    public override void DoOutput(ApplicationAnalysisContext context, string outputRoot)
    {
        var mono = MonoGameContext.Current ?? throw new InvalidOperationException("No Mono game context loaded.");
        var outDir = Path.Combine(outputRoot, "MonoAssemblies");
        Directory.CreateDirectory(outDir);

        Logger.InfoNewline($"Copying {mono.Assemblies.Count} Mono assembly(ies) to {outDir}...", "MonoAssemblies");

        foreach (var assemblyInfo in mono.Assemblies)
        {
            try
            {
                File.Copy(assemblyInfo.OriginalPath, Path.Combine(outDir, Path.GetFileName(assemblyInfo.OriginalPath)), true);
            }
            catch (Exception e)
            {
                Logger.WarnNewline($"  Failed to copy {Path.GetFileName(assemblyInfo.OriginalPath)}: {e.Message}", "MonoAssemblies");
            }
        }

        Logger.InfoNewline($"Done. Open these .dll files in ILSpy (ilspycmd Game.dll -p -o out) to decompile.", "MonoAssemblies");
    }
}
