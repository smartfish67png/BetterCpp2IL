using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime;
using CommandLine;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.Utils;
using Pastel;
#if !DEBUG
using Cpp2IL.Core.Exceptions;
#endif
using LibCpp2IL;
using AssetRipper.Primitives;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Mono;

namespace Cpp2IL;

internal static class Program
{
    private static readonly List<string> PathsToDeleteOnExit = [];

    public static readonly string Cpp2IlVersionString = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    private static void ResolvePathsFromCommandLine(string? gamePath, string? inputExeName, ref Cpp2IlRuntimeArgs args)
    {
        if (gamePath is null or { Length: 0 })
            throw new SoftException("No force options provided, and no game path was provided either. Please provide a game path or use the --force- options.");

        Logger.VerboseNewline("Beginning path resolution...");

        if (Directory.Exists(gamePath) && File.Exists(Path.Combine(gamePath, "Contents/Frameworks/GameAssembly.dylib")))
            HandleMacOSGamePath(gamePath, inputExeName, ref args);
        else if (Directory.Exists(gamePath) && File.Exists(Path.Combine(gamePath, "GameAssembly.so")))
            HandleLinuxGamePath(gamePath, inputExeName, ref args);
        else if (Directory.Exists(gamePath))
        {
            if (HandleMonoGamePath(gamePath, inputExeName, ref args))
                return;
            HandleWindowsGamePath(gamePath, inputExeName, ref args);
        }
        else if (File.Exists(gamePath) && Path.GetExtension(gamePath).ToLowerInvariant() == ".apk")
            HandleSingleApk(gamePath, ref args);
        else if (File.Exists(gamePath) && Path.GetExtension(gamePath).ToLowerInvariant() is ".xapk" or ".apkm")
            HandleXapk(gamePath, ref args);
        else if (File.Exists(gamePath) && Path.GetExtension(gamePath).ToLowerInvariant() is ".ipa" or ".tipa")
            HandleIpa(gamePath, ref args);
        else
        {
            if (!Cpp2IlPluginManager.TryProcessGamePath(gamePath, ref args))
                throw new SoftException($"Could not find a valid unity game at {gamePath}");
        }
    }

    private static void HandleMacOSGamePath(string gamePath, string? inputExeName, ref Cpp2IlRuntimeArgs args)
    {
        //macOS game.
        args.PathToAssembly = Path.Combine(gamePath, "Contents", "Frameworks", "GameAssembly.dylib");
        var exeName = Path.GetFileName(Directory.GetFiles(Path.Combine(gamePath, "Contents", "MacOS"))
            .FirstOrDefault(f => MiscUtils.BlacklistedExecutableFilenames.Any(f.EndsWith)));

        exeName = inputExeName ?? exeName;

        Logger.VerboseNewline($"Trying HandleMacOSGamePath as provided bundle contains GameAssembly.dylib, potential GA is {args.PathToAssembly} and executable {exeName}");

        if (exeName == null)
            throw new SoftException("Failed to locate any executable in the provided game directory. Make sure the path is correct, and if you *really* know what you're doing (and know it's not supported), use the force options, documented if you provide --help.");

        var unityPlayerPath = Path.Combine(gamePath, "Contents", "MacOS", exeName);
        var gameDataPath = Path.Combine(gamePath, "Contents", "Resources", "Data");
        args.PathToMetadata = Path.Combine(gameDataPath, "il2cpp_data", "Metadata", "global-metadata.dat");

        if (!File.Exists(args.PathToAssembly) || !File.Exists(unityPlayerPath) || !File.Exists(args.PathToMetadata))
            throw new SoftException("Invalid game-path or exe-name specified. Failed to find one of the following:\n" +
                                    $"\t{args.PathToAssembly}\n" +
                                    $"\t{unityPlayerPath}\n" +
                                    $"\t{args.PathToMetadata}\n");

        Logger.VerboseNewline($"Found probable macOS game at path: {gamePath}. Attempting to get unity version...");

        var uv = Cpp2IlApi.DetermineUnityVersion(unityPlayerPath, gameDataPath);
        Logger.VerboseNewline($"First-attempt unity version detection gave: {uv}");

        if (uv == default)
        {
            Logger.Warn("Could not determine unity version, probably due to not running on windows and not having any assets files to determine it from. Enter unity version, if known, in the format of (xxxx.x.x), else nothing to fail: ");
            var userInputUv = Console.ReadLine();

            if (!string.IsNullOrEmpty(userInputUv))
                uv = UnityVersion.Parse(userInputUv);

            if (uv == default)
                throw new SoftException("Failed to determine unity version. If you're not running on windows, I need a globalgamemanagers file or a data.unity3d file, or you need to use the force options.");
        }

        args.UnityVersion = uv;

        if (args.UnityVersion.Major < 4)
        {
            Logger.WarnNewline($"Fail once: Unity version of provided executable is {args.UnityVersion}. This is probably not the correct version. Retrying with alternative method...");

            var readUnityVersionFrom = Path.Combine(gameDataPath, "globalgamemanagers");
            if (File.Exists(readUnityVersionFrom))
                args.UnityVersion = Cpp2IlApi.GetVersionFromGlobalGameManagers(File.ReadAllBytes(readUnityVersionFrom));
            else
            {
                readUnityVersionFrom = Path.Combine(gameDataPath, "data.unity3d");
                using var stream = File.OpenRead(readUnityVersionFrom);

                args.UnityVersion = Cpp2IlApi.GetVersionFromDataUnity3D(stream);
            }
        }

        Logger.InfoNewline($"Determined game's unity version to be {args.UnityVersion}");

        if (args.UnityVersion.Major <= 4)
            throw new SoftException($"Unable to determine a valid unity version (got {args.UnityVersion})");

        args.Valid = true;
    }

    private static void HandleLinuxGamePath(string gamePath, string? inputExeName, ref Cpp2IlRuntimeArgs args)
    {
        //Linux game.
        args.PathToAssembly = Path.Combine(gamePath, "GameAssembly.so");
        var exeName = Path.GetFileName(Directory.GetFiles(gamePath)
            .FirstOrDefault(f =>
                (f.EndsWith(".x86_64") || f.EndsWith(".x86")) &&
                !MiscUtils.BlacklistedExecutableFilenames.Any(f.EndsWith)));

        exeName = inputExeName ?? exeName;

        Logger.VerboseNewline($"Trying HandleLinuxGamePath as provided directory contains a GameAssembly.so, potential GA is {args.PathToAssembly} and executable {exeName}");

        if (exeName == null)
            throw new SoftException("Failed to locate any executable in the provided game directory. Make sure the path is correct, and if you *really* know what you're doing (and know it's not supported), use the force options, documented if you provide --help.");

        var exeNameNoExt = exeName.Replace(".x86_64", "").Replace(".x86", "");

        var unityPlayerPath = Path.Combine(gamePath, exeName);
        args.PathToMetadata = Path.Combine(gamePath, $"{exeNameNoExt}_Data", "il2cpp_data", "Metadata", "global-metadata.dat");

        if (!File.Exists(args.PathToAssembly) || !File.Exists(unityPlayerPath) || !File.Exists(args.PathToMetadata))
            throw new SoftException("Invalid game-path or exe-name specified. Failed to find one of the following:\n" +
                                    $"\t{args.PathToAssembly}\n" +
                                    $"\t{unityPlayerPath}\n" +
                                    $"\t{args.PathToMetadata}\n");

        Logger.VerboseNewline($"Found probable linux game at path: {gamePath}. Attempting to get unity version...");
        var gameDataPath = Path.Combine(gamePath, $"{exeNameNoExt}_Data");
        var uv = Cpp2IlApi.DetermineUnityVersion(unityPlayerPath, gameDataPath);
        Logger.VerboseNewline($"First-attempt unity version detection gave: {uv}");

        if (uv == default)
        {
            Logger.Warn("Could not determine unity version, probably due to not running on windows and not having any assets files to determine it from. Enter unity version, if known, in the format of (xxxx.x.x), else nothing to fail: ");
            var userInputUv = Console.ReadLine();

            if (!string.IsNullOrEmpty(userInputUv))
                uv = UnityVersion.Parse(userInputUv);

            if (uv == default)
                throw new SoftException("Failed to determine unity version. If you're not running on windows, I need a globalgamemanagers file or a data.unity3d file, or you need to use the force options.");
        }

        args.UnityVersion = uv;

        if (args.UnityVersion.Major < 4)
        {
            Logger.WarnNewline($"Fail once: Unity version of provided executable is {args.UnityVersion}. This is probably not the correct version. Retrying with alternative method...");

            var readUnityVersionFrom = Path.Combine(gameDataPath, "globalgamemanagers");
            if (File.Exists(readUnityVersionFrom))
                args.UnityVersion = Cpp2IlApi.GetVersionFromGlobalGameManagers(File.ReadAllBytes(readUnityVersionFrom));
            else
            {
                readUnityVersionFrom = Path.Combine(gameDataPath, "data.unity3d");
                using var stream = File.OpenRead(readUnityVersionFrom);

                args.UnityVersion = Cpp2IlApi.GetVersionFromDataUnity3D(stream);
            }
        }

        Logger.InfoNewline($"Determined game's unity version to be {args.UnityVersion}");

        if (args.UnityVersion.Major <= 4)
            throw new SoftException($"Unable to determine a valid unity version (got {args.UnityVersion})");

        args.Valid = true;
    }

    private static void HandleWindowsGamePath(string gamePath, string? inputExeName, ref Cpp2IlRuntimeArgs args)
    {
        //Windows game.
        args.PathToAssembly = Path.Combine(gamePath, "GameAssembly.dll");

        var exeName = inputExeName;
        
        //Try by _Data folder
        exeName ??= Directory.GetDirectories(gamePath)
            .FirstOrDefault(d => d.EndsWith("_Data") && File.Exists(Path.Combine(d, "il2cpp_data", "Metadata", "global-metadata.dat")))?.Replace("_Data", "");
        
        //Then by exe files in the root, ignoring blacklisted ones
        exeName ??= Path.GetFileNameWithoutExtension(Directory.GetFiles(gamePath)
            .FirstOrDefault(f => f.EndsWith(".exe") && !MiscUtils.BlacklistedExecutableFilenames.Any(f.EndsWith)));

        Logger.VerboseNewline($"Trying HandleWindowsGamePath as provided path is a directory with no GameAssembly.so, potential GA is {args.PathToAssembly} and executable {exeName}");

        if (exeName == null)
            throw new SoftException("Failed to locate any executable in the provided game directory. Make sure the path is correct, and if you *really* know what you're doing (and know it's not supported), use the force options, documented if you provide --help.");

        var unityPlayerPath = Path.Combine(gamePath, $"{exeName}.exe");
        args.PathToMetadata = Path.Combine(gamePath, $"{exeName}_Data", "il2cpp_data", "Metadata", "global-metadata.dat");

        if (!File.Exists(args.PathToAssembly) || !File.Exists(unityPlayerPath) || !File.Exists(args.PathToMetadata))
            throw new SoftException("Invalid game-path or exe-name specified. Failed to find one of the following:\n" +
                                    $"\t{args.PathToAssembly}\n" +
                                    $"\t{unityPlayerPath}\n" +
                                    $"\t{args.PathToMetadata}\n");

        Logger.VerboseNewline($"Found probable windows game at path: {gamePath}. Attempting to get unity version...");
        var gameDataPath = Path.Combine(gamePath, $"{exeName}_Data");
        var uv = Cpp2IlApi.DetermineUnityVersion(unityPlayerPath, gameDataPath);
        Logger.VerboseNewline($"First-attempt unity version detection gave: {uv}");

        if (uv == default)
        {
            Logger.Warn("Could not determine unity version, probably due to not running on windows and not having any assets files to determine it from. Enter unity version, if known, in the format of (xxxx.x.x), else nothing to fail: ");
            var userInputUv = Console.ReadLine();

            if (!string.IsNullOrEmpty(userInputUv))
                uv = UnityVersion.Parse(userInputUv);

            if (uv == default)
                throw new SoftException("Failed to determine unity version. If you're not running on windows, I need a globalgamemanagers file or a data.unity3d file, or you need to use the force options.");
        }

        args.UnityVersion = uv;

        if (args.UnityVersion.Major < 4)
        {
            Logger.WarnNewline($"Fail once: Unity version of provided executable is {args.UnityVersion}. This is probably not the correct version. Retrying with alternative method...");

            var readUnityVersionFrom = Path.Combine(gameDataPath, "globalgamemanagers");
            if (File.Exists(readUnityVersionFrom))
                args.UnityVersion = Cpp2IlApi.GetVersionFromGlobalGameManagers(File.ReadAllBytes(readUnityVersionFrom));
            else
            {
                readUnityVersionFrom = Path.Combine(gameDataPath, "data.unity3d");
                using var stream = File.OpenRead(readUnityVersionFrom);

                args.UnityVersion = Cpp2IlApi.GetVersionFromDataUnity3D(stream);
            }
        }

        Logger.InfoNewline($"Determined game's unity version to be {args.UnityVersion}");

        if (args.UnityVersion.Major <= 4)
            throw new SoftException($"Unable to determine a valid unity version (got {args.UnityVersion})");

        args.Valid = true;
    }

    private static bool HandleMonoGamePath(string gamePath, string? inputExeName, ref Cpp2IlRuntimeArgs args)
    {
        //A Mono (managed / JIT) Unity game ships standard .NET assemblies in <Exe>_Data/Managed
        //instead of an IL2CPP binary + global-metadata.dat. Detect that here.

        string? exeName = inputExeName;

        //Prefer a *_Data folder that actually contains a Managed directory with dlls
        exeName ??= Directory.GetDirectories(gamePath)
            .Where(d => d.EndsWith("_Data") && Directory.Exists(Path.Combine(d, "Managed")) && Directory.GetFiles(Path.Combine(d, "Managed"), "*.dll").Length > 0)
            .Select(d => d.Replace("_Data", ""))
            .FirstOrDefault();

        //Then fall back to an exe file in the root
        exeName ??= Path.GetFileNameWithoutExtension(Directory.GetFiles(gamePath)
            .FirstOrDefault(f => f.EndsWith(".exe") && !MiscUtils.BlacklistedExecutableFilenames.Any(f.EndsWith)));

        if (exeName == null)
            return false;

        var managedDir = Path.Combine(gamePath, $"{exeName}_Data", "Managed");
        if (!Directory.Exists(managedDir) || Directory.GetFiles(managedDir, "*.dll").Length == 0)
            return false;

        //If there's a GameAssembly binary, this is IL2CPP, not Mono - don't claim it.
        if (File.Exists(Path.Combine(gamePath, "GameAssembly.dll")))
            return false;

        Logger.InfoNewline($"Detected Mono (managed / JIT) Unity game. Managed directory: {managedDir}", "Mono");
        args.ManagedDirectory = managedDir;
        args.IsMono = true;
        args.Valid = true;
        return true;
    }

    private static void HandleSingleApk(string gamePath, ref Cpp2IlRuntimeArgs args)
    {
        //APK
        //Metadata: assets/bin/Data/Managed/Metadata
        //Binary: lib/(armeabi-v7a)|(arm64-v8a)/libil2cpp.so

        Logger.VerboseNewline("Trying HandleSingleApk as provided path is an apk file");

        Logger.InfoNewline($"Attempting to extract required files from APK {gamePath}", "APK");

        using var stream = File.OpenRead(gamePath);
        using var zipArchive = new ZipArchive(stream);

        var globalMetadata = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/Managed/Metadata/global-metadata.dat"));
        var binary = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("lib/x86_64/libil2cpp.so"));
        binary ??= zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("lib/x86/libil2cpp.so"));
        binary ??= zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("lib/arm64-v8a/libil2cpp.so"));
        binary ??= zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("lib/armeabi-v7a/libil2cpp.so"));

        var globalgamemanagers = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/globalgamemanagers"));
        var dataUnity3d = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/data.unity3d"));

        if (binary == null)
            throw new SoftException("Could not find libil2cpp.so inside the apk.");
        if (globalMetadata == null)
            throw new SoftException("Could not find global-metadata.dat inside the apk");
        if (globalgamemanagers == null && dataUnity3d == null)
            throw new SoftException("Could not find globalgamemanagers or data.unity3d inside the apk");

        var tempFileBinary = Path.GetTempFileName();
        var tempFileMeta = Path.GetTempFileName();

        PathsToDeleteOnExit.Add(tempFileBinary);
        PathsToDeleteOnExit.Add(tempFileMeta);

        Logger.InfoNewline($"Extracting APK/{binary.FullName} to {tempFileBinary}", "APK");
        binary.ExtractToFile(tempFileBinary, true);
        Logger.InfoNewline($"Extracting APK/{globalMetadata.FullName} to {tempFileMeta}", "APK");
        globalMetadata.ExtractToFile(tempFileMeta, true);

        args.PathToAssembly = tempFileBinary;
        args.PathToMetadata = tempFileMeta;

        if (globalgamemanagers != null)
        {
            Logger.InfoNewline("Reading globalgamemanagers to determine unity version...", "APK");
            var ggmBytes = new byte[0x40];
            using var ggmStream = globalgamemanagers.Open();

            ggmStream.ReadExactly(ggmBytes, 0, 0x40);

            args.UnityVersion = Cpp2IlApi.GetVersionFromGlobalGameManagers(ggmBytes);
        }
        else
        {
            Logger.InfoNewline("Reading data.unity3d to determine unity version...", "APK");
            using var du3dStream = dataUnity3d!.Open();

            args.UnityVersion = Cpp2IlApi.GetVersionFromDataUnity3D(du3dStream);
        }

        Logger.InfoNewline($"Determined game's unity version to be {args.UnityVersion}", "APK");

        args.Valid = true;
    }

    private static void HandleXapk(string gamePath, ref Cpp2IlRuntimeArgs args)
    {
        //XAPK file
        //Contains two APKs - one starting with `config.` and one with the package name
        //The config one is architecture-specific and so contains the binary
        //The other contains the metadata

        Logger.VerboseNewline("Trying HandleXapk as provided path is an xapk or apkm file");

        Logger.InfoNewline($"Attempting to extract required files from XAPK {gamePath}", "XAPK");

        using var xapkStream = File.OpenRead(gamePath);
        using var xapkZip = new ZipArchive(xapkStream);

        ZipArchiveEntry? configApk = null;
        var configApks = xapkZip.Entries.Where(e => e.FullName.Contains("config.") && e.FullName.EndsWith(".apk")).ToList();

        var instructionSetPreference = new[] { "arm64_v8a", "arm64", "armeabi_v7a", "arm" };
        foreach (var instructionSet in instructionSetPreference)
        {
            configApk = configApks.FirstOrDefault(e => e.FullName.Contains(instructionSet));
            if (configApk != null)
                break;
        }

        //Try for base.apk, else find any apk that isn't the config apk
        var mainApk = xapkZip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".apk") && e.FullName.Contains("base.apk"))
                      ?? xapkZip.Entries.FirstOrDefault(e => e != configApk && e.FullName.EndsWith(".apk"));

        Logger.InfoNewline($"Identified APKs inside XAPK - config: {configApk?.FullName}, mainPackage: {mainApk?.FullName}", "XAPK");

        if (configApk == null)
            throw new SoftException("Could not find a config apk inside the XAPK");
        if (mainApk == null)
            throw new SoftException("Could not find a main apk inside the XAPK");

        using var configZip = new ZipArchive(configApk.Open());
        using var mainZip = new ZipArchive(mainApk.Open());
        var binary = configZip.Entries.FirstOrDefault(e => e.FullName.EndsWith("libil2cpp.so"));
        var globalMetadata = mainZip.Entries.FirstOrDefault(e => e.FullName.EndsWith("global-metadata.dat"));

        var globalgamemanagers = mainZip.Entries.FirstOrDefault(e => e.FullName.EndsWith("globalgamemanagers"));
        var dataUnity3d = mainZip.Entries.FirstOrDefault(e => e.FullName.EndsWith("data.unity3d"));

        if (binary == null)
            throw new SoftException("Could not find libil2cpp.so inside the config APK");
        if (globalMetadata == null)
            throw new SoftException("Could not find global-metadata.dat inside the main APK");
        if (globalgamemanagers == null && dataUnity3d == null)
            throw new SoftException("Could not find globalgamemanagers or data.unity3d inside the main APK");

        var tempFileBinary = Path.GetTempFileName();
        var tempFileMeta = Path.GetTempFileName();

        PathsToDeleteOnExit.Add(tempFileBinary);
        PathsToDeleteOnExit.Add(tempFileMeta);

        Logger.InfoNewline($"Extracting XAPK/{configApk.Name}/{binary.FullName} to {tempFileBinary}", "XAPK");
        binary.ExtractToFile(tempFileBinary, true);
        Logger.InfoNewline($"Extracting XAPK{mainApk.Name}/{globalMetadata.FullName} to {tempFileMeta}", "XAPK");
        globalMetadata.ExtractToFile(tempFileMeta, true);

        args.PathToAssembly = tempFileBinary;
        args.PathToMetadata = tempFileMeta;

        if (globalgamemanagers != null)
        {
            Logger.InfoNewline("Reading globalgamemanagers to determine unity version...", "XAPK");
            var ggmBytes = new byte[0x40];
            using var ggmStream = globalgamemanagers.Open();

            ggmStream.ReadExactly(ggmBytes, 0, 0x40);

            args.UnityVersion = Cpp2IlApi.GetVersionFromGlobalGameManagers(ggmBytes);
        }
        else
        {
            Logger.InfoNewline("Reading data.unity3d to determine unity version...", "XAPK");
            using var du3dStream = dataUnity3d!.Open();

            args.UnityVersion = Cpp2IlApi.GetVersionFromDataUnity3D(du3dStream);
        }

        Logger.InfoNewline($"Determined game's unity version to be {args.UnityVersion}", "XAPK");

        args.Valid = true;
    }

    private static void HandleIpa(string gamePath, ref Cpp2IlRuntimeArgs args)
    {
        //IPA
        //Metadata: Payload/AppName.app/Data/Managed/Metadata/global-metadata.dat
        //Binary: Payload/AppName.app/Frameworks/UnityFramework.framework/UnityFramework
        //GlobalGameManager: Payload/AppName.app/Data/globalgamemanagers
        //Unity3d: Payload/AppName.app/Data/data.unity3d

        Logger.VerboseNewline("Trying HandleIpa as provided path is an ipa or tipa file");

        Logger.InfoNewline($"Attempting to extract required files from IPA {gamePath}", "IPA");

        using var stream = File.OpenRead(gamePath);
        using var zipArchive = new ZipArchive(stream);

        var globalMetadata = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("Data/Managed/Metadata/global-metadata.dat"));
        var binary = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("Frameworks/UnityFramework.framework/UnityFramework"));

        var globalgamemanagers = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("Data/globalgamemanagers"));
        var dataUnity3d = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("Data/data.unity3d"));

        if (binary == null)
            throw new SoftException("Could not find UnityFramework inside the ipa.");
        if (globalMetadata == null)
            throw new SoftException("Could not find global-metadata.dat inside the ipa.");
        if (globalgamemanagers == null && dataUnity3d == null)
            throw new SoftException("Could not find globalgamemanagers or unity3d inside the ipa.");

        var tempFileBinary = Path.GetTempFileName();
        var tempFileMeta = Path.GetTempFileName();

        PathsToDeleteOnExit.Add(tempFileBinary);
        PathsToDeleteOnExit.Add(tempFileMeta);

        Logger.InfoNewline($"Extracting IPA/{binary.FullName} to {tempFileBinary}", "IPA");
        binary.ExtractToFile(tempFileBinary, true);
        Logger.InfoNewline($"Extracting IPA/{globalMetadata.FullName} to {tempFileMeta}", "IPA");
        globalMetadata.ExtractToFile(tempFileMeta, true);

        args.PathToAssembly = tempFileBinary;
        args.PathToMetadata = tempFileMeta;

        if (globalgamemanagers != null)
        {
            Logger.InfoNewline("Reading globalgamemanagers to determine unity version...", "IPA");
            var ggmBytes = new byte[0x40];
            using var ggmStream = globalgamemanagers.Open();

            ggmStream.ReadExactly(ggmBytes, 0, 0x40);

            args.UnityVersion = Cpp2IlApi.GetVersionFromGlobalGameManagers(ggmBytes);
        }
        else
        {
            Logger.InfoNewline("Reading data.unity3d to determine unity version...", "IPA");
            using var du3dStream = dataUnity3d!.Open();

            args.UnityVersion = Cpp2IlApi.GetVersionFromDataUnity3D(du3dStream);
        }

        Logger.InfoNewline($"Determined game's unity version to be {args.UnityVersion}", "IPA");

        args.Valid = true;
    }

#if !NETFRAMEWORK
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, "Cpp2IL.CommandLineArgs", "Cpp2IL")]
#endif
    private static Cpp2IlRuntimeArgs GetRuntimeOptionsFromCommandLine(string[] commandLine)
    {
        var parserResult = new Parser(settings =>
        {
            settings.AllowMultiInstance = true;
            settings.HelpWriter = Console.Out;
        })
            .ParseArguments<CommandLineArgs>(commandLine);

        if (parserResult is NotParsed<CommandLineArgs> notParsed && notParsed.Errors.Count() == 1 && notParsed.Errors.All(e => e.Tag is ErrorType.VersionRequestedError or ErrorType.HelpRequestedError))
            //Version or help requested
            Environment.Exit(0);

        if (parserResult is not Parsed<CommandLineArgs> { Value: { } options })
            throw new SoftException("Failed to parse command line arguments");

        ConsoleLogger.ShowVerbose = options.Verbose;

#pragma warning disable IL2026 // RequiresUnreferencedCode
        Cpp2IlApi.Init();
#pragma warning restore IL2026

        if (options.ListProcessors)
        {
            Logger.InfoNewline("Available processors:");
            foreach (var cpp2IlProcessingLayer in ProcessingLayerRegistry.AllProcessingLayers)
                Console.WriteLine($"  ID: {cpp2IlProcessingLayer.Id}   Name: {cpp2IlProcessingLayer.Name}");
            Environment.Exit(0);
        }

        if (options.ListOutputFormats)
        {
            Logger.InfoNewline("Available output formats:");
            foreach (var cpp2IlOutputFormat in OutputFormatRegistry.AllOutputFormats)
                Console.WriteLine($"  ID: {cpp2IlOutputFormat.OutputFormatId}   Name: {cpp2IlOutputFormat.OutputFormatName}");
            Environment.Exit(0);
        }

        if (!options.AreForceOptionsValid)
            throw new SoftException("Invalid force option configuration");

        Cpp2IlApi.ConfigureLib(false);

        var result = new Cpp2IlRuntimeArgs();

        if (options.ForcedBinaryPath == null)
        {
#if !NET472
            if (options.GamePath != null && options.GamePath.StartsWith('~'))
                options.GamePath = string.Concat(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), options.GamePath.AsSpan(1));
#else
            if (options.GamePath != null && options.GamePath.StartsWith("~"))
                options.GamePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + options.GamePath[1..];
#endif

            ResolvePathsFromCommandLine(options.GamePath, options.ExeName, ref result);
        }
        else
        {
            Logger.WarnNewline("Using force options, I sure hope you know what you're doing!");
            result.PathToAssembly = options.ForcedBinaryPath!;
            result.PathToMetadata = options.ForcedMetadataPath!;
            result.UnityVersion = UnityVersion.Parse(options.ForcedUnityVersion!);

            if (result.UnityVersion.Type == UnityVersionType.Alpha && result.UnityVersion.Build == 0)
                //Map a0 to f1 - we assume the user simply didn't provide the final part of the version number
                result.UnityVersion = new UnityVersion(result.UnityVersion.Major, result.UnityVersion.Minor, result.UnityVersion.Build, UnityVersionType.Final, 1);

            result.Valid = true;
        }

        result.WasmFrameworkJsFile = options.WasmFrameworkFilePath;

        result.OutputRootDirectory = options.OutputRootDir;

        result.LowMemoryMode = options.LowMemoryMode;

        // if(string.IsNullOrEmpty(options.OutputFormatId))      // throw new SoftException("No output format specified, so nothing to do!");

        if (options.OutputFormatIds.Any() == true)
        {
            try
            {
                result.OutputFormats = options.OutputFormatIds.Select(OutputFormatRegistry.GetFormat).ToList();
                Logger.VerboseNewline($"Selected output formats: [{string.Join(", ", options.OutputFormatIds)}]");

                if (!string.IsNullOrEmpty(options.TypeFilter))
                {
                    var filter = new HashSet<string>(options.TypeFilter!.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
                    CSharpSourceOutputFormat.TypeFilter = filter;
                    Logger.VerboseNewline($"Applied type filter: [{string.Join(", ", filter)}]");
                }
            }
            catch (Exception e)
            {
                throw new SoftException(e.Message);
            }
        }

        try
        {
            result.ProcessingLayersToRun = options.ProcessorsToUse.Select(ProcessingLayerRegistry.GetById).ToList();
            if (result.ProcessingLayersToRun.Count > 0)
                Logger.VerboseNewline($"Selected processing layers: {string.Join(", ", result.ProcessingLayersToRun.Select(l => l.Name))}");
            else
                Logger.VerboseNewline("No processing layers requested");
        }
        catch (Exception e)
        {
            throw new SoftException(e.Message);
        }

        try
        {
            options.ProcessorConfigOptions.Select(c => c.Split('=')).ToList().ForEach(s => result.ProcessingLayerConfigurationOptions.Add(s[0], s[1]));
        }
        catch (IndexOutOfRangeException)
        {
            throw new SoftException("Processor config options must be in the format 'key=value'");
        }

        return result;
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        PrintBanner();
        ConsoleLogger.Initialize();

        Logger.InfoNewline($"Running on {Environment.OSVersion.Platform} | .NET {Environment.Version}");
        Logger.InfoNewline($"Memory: {GC.GetTotalMemory(false) / 1024 / 1024}MB allocated | Cores: {Environment.ProcessorCount}");

        try
        {
            var runtimeArgs = GetRuntimeOptionsFromCommandLine(args);

            if (runtimeArgs.LowMemoryMode)
                //Force an early collection for all the zip shenanigans we may have just done
                GC.Collect();

            return MainWithArgs(runtimeArgs);
        }
        catch (SoftException e)
        {
            Logger.ErrorNewline($"Execution Failed: {e.Message}");
            return -1;
        }
#if !DEBUG
            catch (DllSaveException e)
            {
                Logger.ErrorNewline(e.ToString());
                Console.WriteLine();
                Console.WriteLine();
                Logger.ErrorNewline("Waiting for you to press enter - feel free to copy the error...");
                Console.ReadLine();

                return -1;
            }
            catch (LibCpp2ILInitializationException e)
            {
                Logger.ErrorNewline($"\n\n{e}\n\nWaiting for you to press enter - feel free to copy the error...");
                Console.ReadLine();
                return -1;
            }
#endif
    }

    private static void PrintBanner()
    {
        var sp66 = new string(' ', 66);
        var sp11 = new string(' ', 11);
        var sp45 = new string(' ', 45);

        Console.WriteLine();
        Console.WriteLine("    \u2554" + new string('\u2550', 66) + "\u2557");
        Console.WriteLine("    \u2551" + sp66 + "\u2551");
        Console.WriteLine("    \u2551" + "  CPP2IL - IL2CPP Decompiler & Source Reconstructor".Pastel(Color.FromArgb(0, 200, 255)) + sp11 + "  \u2551");
        Console.WriteLine("    \u2551" + "  Enhanced Edition v2.0".Pastel(Color.FromArgb(100, 150, 255)) + sp45 + "\u2551");
        Console.WriteLine("    \u2551" + sp66 + "\u2551");
        Console.WriteLine("    \u255A" + new string('\u2550', 66) + "\u255D");

        Console.WriteLine();
        Console.WriteLine(@"
   ░░░░░░  ░░░░░░░ ░░░░░░░░ ░░░░░░░░ ░░░░░░░ ░░░░░░   ░░░░░░ ░░░░░░  ░░░░░░  ░░░░░░  ░░ ░░
   ▒▒   ▒▒ ▒▒         ▒▒       ▒▒    ▒▒      ▒▒   ▒▒ ▒▒      ▒▒   ▒▒ ▒▒   ▒▒      ▒▒ ▒▒ ▒▒
   ▒▒▒▒▒▒  ▒▒▒▒▒      ▒▒       ▒▒    ▒▒▒▒▒   ▒▒▒▒▒▒  ▒▒      ▒▒▒▒▒▒  ▒▒▒▒▒▒   ▒▒▒▒▒  ▒▒ ▒▒
   ▓▓   ▓▓ ▓▓         ▓▓       ▓▓    ▓▓      ▓▓   ▓▓ ▓▓      ▓▓      ▓▓      ▓▓      ▓▓ ▓▓
   ██████  ███████    ██       ██    ███████ ██   ██  ██████ ██      ██      ███████ ██ ███████");

        Console.WriteLine();
        Console.WriteLine($"   Version {Cpp2IlVersionString}".Pastel(Color.FromArgb(150, 150, 150)));
        Console.WriteLine($"   Enhanced by OmegaNatiry3 | Original by Samboy063".Pastel(Color.FromArgb(100, 100, 100)));
        Console.WriteLine();
        Console.WriteLine("   \u2500".Pastel(Color.FromArgb(60, 60, 60)) + new string('\u2500', 68).Pastel(Color.FromArgb(60, 60, 60)) + "\u2500".Pastel(Color.FromArgb(60, 60, 60)));
        Console.WriteLine();
    }

    public static int MainWithArgs(Cpp2IlRuntimeArgs runtimeArgs)
    {
        if (!runtimeArgs.Valid)
            throw new SoftException("Arguments have Valid = false");

        Cpp2IlApi.RuntimeOptions = runtimeArgs;

        var executionStart = DateTime.Now;
        var stageStart = DateTime.Now;

        Logger.InfoNewline("\n\u2554" + new string('\u2550', 58) + "\u2557", "Pipeline");
        Logger.InfoNewline("\u2551 Starting pipeline...".Pastel(Color.FromArgb(0, 200, 255)), "Pipeline");

        if (runtimeArgs.OutputFormats != null)
        {
            foreach (Cpp2IlOutputFormat format in runtimeArgs.OutputFormats)
            {
                format.OnOutputFormatSelected();
            }
        }

        GCSettings.LatencyMode = runtimeArgs.LowMemoryMode ? GCLatencyMode.Interactive : GCLatencyMode.SustainedLowLatency;

        if (runtimeArgs.WasmFrameworkJsFile != null)
        {
            Logger.InfoNewline("\u2551 Parsing WASM framework...", "Pipeline");
            try
            {
                var frameworkJs = File.ReadAllText(runtimeArgs.WasmFrameworkJsFile);
                var remaps = WasmUtils.ExtractAndParseDynCallRemaps(frameworkJs);
                Logger.InfoNewline($"  \u2713 Parsed {remaps.Count} dynCall remaps from {runtimeArgs.WasmFrameworkJsFile}");
                LibCpp2IlBinaryRegistry.WasmRemappedDynCallFunctions = remaps;
            }
            catch (Exception e)
            {
                LibCpp2IlBinaryRegistry.WasmRemappedDynCallFunctions = null;
                Logger.WarnNewline($"Failed to parse dynCall remaps from Wasm Framework Javascript File: {e}. They will not be used, so you probably won't get method bodies!");
            }
        }
        else
            LibCpp2IlBinaryRegistry.WasmRemappedDynCallFunctions = null;

        Logger.InfoNewline("\u2551 Initializing IL2CPP metadata...", "Pipeline");
        stageStart = DateTime.Now;

        if (runtimeArgs.IsMono)
            return RunMonoPipeline(runtimeArgs);

        Cpp2IlApi.InitializeLibCpp2Il(runtimeArgs.PathToAssembly, runtimeArgs.PathToMetadata, runtimeArgs.UnityVersion);
        Logger.InfoNewline($"  \u2713 Initialized in {(DateTime.Now - stageStart).TotalSeconds:F1}s");

        if (runtimeArgs.LowMemoryMode)
            GC.Collect();

        foreach (var (key, value) in runtimeArgs.ProcessingLayerConfigurationOptions)
            Cpp2IlApi.CurrentAppContext.PutExtraData(key, value);

        //Pre-process processing layers, allowing them to stop others from running
        Logger.InfoNewline("\u2551 Pre-processing layers...", "Pipeline");
        stageStart = DateTime.Now;
        var layers = runtimeArgs.ProcessingLayersToRun.Clone();
        RunProcessingLayers(runtimeArgs, processingLayer => processingLayer.PreProcess(Cpp2IlApi.CurrentAppContext, layers));
        runtimeArgs.ProcessingLayersToRun = layers;
        Logger.InfoNewline($"  \u2713 Pre-processing complete in {(DateTime.Now - stageStart).TotalSeconds:F1}s");

        //Run processing layers
        Logger.InfoNewline("\u2551 Running processing layers...", "Pipeline");
        stageStart = DateTime.Now;
        RunProcessingLayers(runtimeArgs, processingLayer => processingLayer.Process(Cpp2IlApi.CurrentAppContext));
        Logger.InfoNewline($"  \u2713 Processing complete in {(DateTime.Now - stageStart).TotalSeconds:F1}s");

        Logger.InfoNewline("\u255A" + new string('\u2550', 58) + "\u255D", "Pipeline");

        var outputStart = DateTime.Now;

        if (runtimeArgs.OutputFormats != null)
        {
            foreach (Cpp2IlOutputFormat format in runtimeArgs.OutputFormats)
            {
                if (runtimeArgs.LowMemoryMode)
                    GC.Collect();
                Logger.InfoNewline($"Outputting as {format.OutputFormatName} to {runtimeArgs.OutputRootDirectory}...");
                format.DoOutput(Cpp2IlApi.CurrentAppContext, runtimeArgs.OutputRootDirectory);
                Logger.InfoNewline($"Finished outputting in {(DateTime.Now - outputStart).TotalMilliseconds}ms");
            }
        }
        else
        {
            Logger.WarnNewline("No output format requested, so not outputting anything. The il2cpp game loaded properly though! (Hint: You probably want to specify an output format, try --output-as)");
        }

        // if (runtimeArgs.EnableMetadataGeneration)
        // Cpp2IlApi.GenerateMetadataForAllAssemblies(runtimeArgs.OutputRootDirectory);

        // if (runtimeArgs.EnableAnalysis)
        // Cpp2IlApi.PopulateConcreteImplementations();

        CleanupExtractedFiles();

        Cpp2IlPluginManager.CallOnFinish();

        var totalElapsed = DateTime.Now - executionStart;
        Logger.InfoNewline("");
        Logger.InfoNewline("\u2554" + new string('\u2550', 58) + "\u2557", "Pipeline");
        Logger.InfoNewline(("\u2551 Pipeline complete!").Pastel(Color.FromArgb(0, 255, 100)), "Pipeline");
        Logger.InfoNewline($"\u2551 Total time: {totalElapsed.TotalMinutes:F1}m {totalElapsed.Seconds:D2}s".Pastel(Color.FromArgb(200, 200, 200)), "Pipeline");
        Logger.InfoNewline($"\u2551 Memory: {GC.GetTotalMemory(true) / 1024 / 1024}MB".Pastel(Color.FromArgb(200, 200, 200)), "Pipeline");
        Logger.InfoNewline("\u255A" + new string('\u2550', 58) + "\u255D", "Pipeline");
        return 0;
    }

    private static int RunMonoPipeline(Cpp2IlRuntimeArgs runtimeArgs)
    {
        var executionStart = DateTime.Now;

        Logger.InfoNewline("\n\u2554" + new string('\u2550', 58) + "\u2557", "Pipeline");
        Logger.InfoNewline("\u2551 Starting Mono (managed) pipeline...".Pastel(Color.FromArgb(0, 200, 255)), "Pipeline");

        Logger.InfoNewline("\u2551 Loading Mono managed assemblies...", "Pipeline");
        var stageStart = DateTime.Now;
        MonoGameContext.Load(runtimeArgs.ManagedDirectory!);
        Logger.InfoNewline($"  \u2713 Loaded {MonoGameContext.Current!.Assemblies.Count} assembly(ies), {MonoGameContext.Current.TotalTypeCount} types in {(DateTime.Now - stageStart).TotalSeconds:F1}s", "Pipeline");

        if (runtimeArgs.OutputFormats == null)
        {
            Logger.WarnNewline("No output format requested. Try --output-as=mono_csharp or --output-as=mono_assemblies");
            return 0;
        }

        foreach (var format in runtimeArgs.OutputFormats)
        {
            if (runtimeArgs.LowMemoryMode)
                GC.Collect();

            Logger.InfoNewline($"Outputting as {format.OutputFormatName} to {runtimeArgs.OutputRootDirectory}...");
            format.DoOutput(null!, runtimeArgs.OutputRootDirectory);
        }

        var totalElapsed = DateTime.Now - executionStart;
        Logger.InfoNewline("\u255A" + new string('\u2550', 58) + "\u255D", "Pipeline");
        Logger.InfoNewline(("\u2551 Mono pipeline complete!").Pastel(Color.FromArgb(0, 255, 100)), "Pipeline");
        Logger.InfoNewline($"\u2551 Total time: {totalElapsed.TotalMinutes:F1}m {totalElapsed.Seconds:D2}s".Pastel(Color.FromArgb(200, 200, 200)), "Pipeline");
        Logger.InfoNewline("\u255A" + new string('\u2550', 58) + "\u255D", "Pipeline");
        return 0;
    }

    private static void RunProcessingLayers(Cpp2IlRuntimeArgs runtimeArgs, Action<Cpp2IlProcessingLayer> run)
    {
        foreach (var processingLayer in runtimeArgs.ProcessingLayersToRun)
        {
            var processorStart = DateTime.Now;

            Logger.InfoNewline($"\u2551   \u25B6 {processingLayer.Name}...");

#if !DEBUG
                try
                {
#endif
            run(processingLayer);
#if !DEBUG
                }
                catch (Exception e)
                {
                    Logger.ErrorNewline($"Processing layer {processingLayer.Id} threw an exception: {e}");
                    Environment.Exit(1);
                }
#endif

            if (runtimeArgs.LowMemoryMode)
                GC.Collect();

            var elapsed = (DateTime.Now - processorStart).TotalSeconds;
            Logger.InfoNewline($"  \u2713 {processingLayer.Name} finished in {elapsed:F1}s");
        }
    }

    private static void CleanupExtractedFiles()
    {
        foreach (var p in PathsToDeleteOnExit)
        {
            try
            {
                Logger.InfoNewline($"Cleaning up {p}...");
                File.Delete(p);
            }
            catch (Exception)
            {
                //Ignore
            }
        }
    }

#if !NET7_0_OR_GREATER
    private static void ReadExactly(this Stream stream, byte[] buffer, int offset, int count)
    {
        var totalRead = 0;
        while (totalRead < count)
        {
            var bytesRead = stream.Read(buffer, offset + totalRead, count - totalRead);
            if (bytesRead == 0)
                throw new EndOfStreamException("Could not read enough bytes from stream");
            totalRead += bytesRead;
        }
    }
#endif
}
