#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Serialized;
using Cpp2IL.Core.Logging;

namespace Cpp2IL.Core.Mono;

/// <summary>
/// Holds a single loaded Mono managed assembly and all of its (top-level) types.
/// </summary>
public class MonoAssemblyInfo
{
    public AssemblyDefinition Assembly = null!;
    public string OriginalPath = null!;
    public List<TypeDefinition> AllTypes = new();
}

/// <summary>
/// Represents a Mono (managed / JIT) Unity game that has been loaded via AsmResolver.
/// Unlike IL2CPP, Mono games ship standard .NET assemblies containing IL, so there is
/// no separate metadata file or native binary to parse.
/// </summary>
public class MonoGameContext
{
    /// <summary>
    /// The currently loaded Mono game, if any. Set by <see cref="Load"/>.
    /// </summary>
    public static MonoGameContext Current;

    public string ManagedDirectory = null;
    public List<MonoAssemblyInfo> Assemblies { get; } = new();

    /// <summary>
    /// Load every *.dll from the given Managed directory into memory using AsmResolver.
    /// Assemblies that fail to load are skipped (with a warning) so one bad DLL cannot
    /// abort the whole process.
    /// </summary>
    public static MonoGameContext Load(string managedDirectory)
    {
        var start = DateTime.Now;
        var context = new MonoGameContext
        {
            ManagedDirectory = managedDirectory,
        };

        Logger.InfoNewline($"Loading Mono managed assemblies from {managedDirectory}...", "Mono");

        var dllPaths = Directory.GetFiles(managedDirectory, "*.dll");
        Logger.InfoNewline($"  Found {dllPaths.Length} dll(s) in managed directory.", "Mono");

        //AssemblyDefinition.FromFile probes the containing directory by default, so
        //references between the game's own assemblies (and mscorlib) resolve automatically.
        foreach (var dll in dllPaths)
        {
            try
            {
                var assembly = AssemblyDefinition.FromFile(dll, new ModuleReaderParameters(), false);
                var info = new MonoAssemblyInfo
                {
                    Assembly = assembly,
                    OriginalPath = dll,
                };

                foreach (var module in assembly.Modules)
                foreach (var type in module.TopLevelTypes)
                    info.AllTypes.Add(type);

                context.Assemblies.Add(info);
            }
            catch (Exception e)
            {
                Logger.WarnNewline($"  Failed to load Mono assembly {Path.GetFileName(dll)}: {e.Message}", "Mono");
            }
        }

        Logger.InfoNewline($"  Loaded {context.Assemblies.Count} assembly(ies) OK ({(DateTime.Now - start).TotalMilliseconds:F0}ms)", "Mono");

        Current = context;
        return context;
    }

    /// <summary>
    /// Total number of types across all loaded assemblies.
    /// </summary>
    public int TotalTypeCount => Assemblies.Sum(a => a.AllTypes.Count);
}
