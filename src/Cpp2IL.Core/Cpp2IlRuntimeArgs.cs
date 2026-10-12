using System.Collections.Generic;
using AssetRipper.Primitives;
using Cpp2IL.Core.Api;

namespace Cpp2IL.Core;

public class Cpp2IlRuntimeArgs
{
    //To determine easily if this struct is the default one or not.
    public bool Valid;

    //Core variables
    public UnityVersion UnityVersion;
    public string PathToAssembly = null!;
    public string PathToMetadata = null!;

    //Mono backend variables (used when the game is a Mono (non-IL2CPP) Unity game)
    public bool IsMono;
    public string? ManagedDirectory;

    public string? WasmFrameworkJsFile;

    public List<Cpp2IlProcessingLayer> ProcessingLayersToRun = [];
    public readonly Dictionary<string, string> ProcessingLayerConfigurationOptions = new();

    public IEnumerable<Cpp2IlOutputFormat>? OutputFormats;
    public string OutputRootDirectory = null!;

    public bool LowMemoryMode;
}
