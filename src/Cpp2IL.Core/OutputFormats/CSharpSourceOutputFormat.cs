using System;
using System.Collections.Generic;
using System.CodeDom.Compiler;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using StableNameDotNet.Providers;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Attempts to reconstruct compilable C# source code from the decompiled IL2CPP metadata.
/// This goes beyond the DiffableCs format by including reconstructed method bodies.
/// The generated code is not guaranteed to compile, but aims to be as close as possible.
/// </summary>
public class CSharpSourceOutputFormat : Cpp2IlOutputFormat
{
    public override string OutputFormatId => "csharp_source";
    public override string OutputFormatName => "C# Source Code Reconstruction";

    /// <summary>
    /// Optional set of case-sensitive substrings; when non-null only types whose full or simple
    /// name contains one of these substrings are decompiled. Used for scoped/debug runs.
    /// </summary>
    public static HashSet<string>? TypeFilter { get; set; }

    private static int _totalMethods;
    private static int _successfulMethods;
    private static int _failedMethods;

    public override void DoOutput(ApplicationAnalysisContext context, string outputRoot)
    {
        _totalMethods = 0;
        _successfulMethods = 0;
        _failedMethods = 0;

        outputRoot = Path.Combine(outputRoot, "CSharpSource");

        var overallStart = System.Diagnostics.Stopwatch.StartNew();

        if (Directory.Exists(outputRoot))
        {
            Logger.InfoNewline("Removing old CSharpSource output directory...", "CSharpSourceOutputFormat");
            Directory.Delete(outputRoot, true);
        }

        // Count total types for progress tracking
        var totalTypes = 0;
        var totalAssemblies = context.Assemblies.Count;
        foreach (var assembly in context.Assemblies)
            totalTypes += assembly.TopLevelTypes.Count(t => t is not InjectedTypeAnalysisContext);

        Logger.InfoNewline("Reconstructing C# source code...", "CSharpSourceOutputFormat");
        Logger.InfoNewline($"  Assemblies: {totalAssemblies} | Types: {totalTypes:N0}", "CSharpSourceOutputFormat");

        var files = BuildOutput(context, outputRoot, totalTypes);

        Logger.InfoNewline($"Writing {files.Count} C# source files...", "CSharpSourceOutputFormat");
        var fileIndex = 0;
        foreach (var kvp in files)
        {
            var filePath = kvp.Key;
            var fileContent = kvp.Value;
            var dir = Path.GetDirectoryName(filePath)!;
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(filePath, fileContent.ToString());

            fileIndex++;
            if (fileIndex % 100 == 0 || fileIndex == files.Count)
                ProgressHelper.Report("  Writing files", fileIndex, files.Count);
        }
        ProgressHelper.Finish($"  Files written in {overallStart.Elapsed.TotalSeconds:F1}s");

        if (_totalMethods > 0)
        {
            var percent = Math.Round((_successfulMethods / (float)_totalMethods) * 100);
            ProgressHelper.Separator();
            Logger.InfoNewline($"  \u2713 Source reconstruction complete", "CSharpSourceOutputFormat");
            Logger.InfoNewline($"    Methods: {_totalMethods:N0} total | {_successfulMethods:N0} success | {_failedMethods:N0} failed", "CSharpSourceOutputFormat");
            Logger.InfoNewline($"    Success rate: {percent}% ({_successfulMethods:N0}/{_totalMethods:N0})", "CSharpSourceOutputFormat");
            if (_failedMethods > 0)
                Logger.InfoNewline($"    \u26A0 {_failedMethods} methods have error comments in the output", "CSharpSourceOutputFormat");
        }

        // Write build assessment
        WriteBuildAssessment(context, outputRoot);

        // Generate Unity project structure: .meta files alongside each .cs file
        GenerateUnityMetaFiles(outputRoot);

        // Generate stub Unity project configuration
        var unityRoot = Path.Combine(outputRoot, "..", "UnityProject");
        GenerateUnityProjectStubs(unityRoot);

        Logger.InfoNewline($"  Total output time: {overallStart.Elapsed.TotalSeconds:F1}s", "CSharpSourceOutputFormat");
    }

    private static void GenerateUnityProjectStubs(string unityRoot)
    {
        // Packages/manifest.json
        var packagesDir = Path.Combine(unityRoot, "Packages");
        Directory.CreateDirectory(packagesDir);
        var manifestPath = Path.Combine(packagesDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            File.WriteAllText(manifestPath,
                "{\n" +
                "  \"dependencies\": {\n" +
                "    \"com.unity.modules.ai\": \"1.0.0\",\n" +
                "    \"com.unity.modules.animation\": \"1.0.0\",\n" +
                "    \"com.unity.modules.audio\": \"1.0.0\",\n" +
                "    \"com.unity.modules.imgui\": \"1.0.0\",\n" +
                "    \"com.unity.modules.physics\": \"1.0.0\",\n" +
                "    \"com.unity.modules.physics2d\": \"1.0.0\",\n" +
                "    \"com.unity.modules.ui\": \"1.0.0\",\n" +
                "    \"com.unity.modules.uielements\": \"1.0.0\",\n" +
                "    \"com.unity.modules.umbra\": \"1.0.0\",\n" +
                "    \"com.unity.modules.unityanalytics\": \"1.0.0\",\n" +
                "    \"com.unity.modules.unitywebrequest\": \"1.0.0\",\n" +
                "    \"com.unity.modules.unitywebrequesttexture\": \"1.0.0\",\n" +
                "    \"com.unity.modules.video\": \"1.0.0\",\n" +
                "    \"com.unity.modules.vr\": \"1.0.0\",\n" +
                "    \"com.unity.modules.xr\": \"1.0.0\"\n" +
                "  }\n" +
                "}\n");
        }

        // ProjectSettings/ProjectVersion.txt
        var settingsDir = Path.Combine(unityRoot, "ProjectSettings");
        Directory.CreateDirectory(settingsDir);
        var versionPath = Path.Combine(settingsDir, "ProjectVersion.txt");
        if (!File.Exists(versionPath))
        {
            File.WriteAllText(versionPath,
                "m_EditorVersion: 2020.3.49f1\n" +
                "m_EditorVersionWithRevision: 2020.3.49f1 (somehash)\n");
        }

        // ProjectSettings/ProjectSettings.asset (minimal stub)
        var projectSettingsPath = Path.Combine(settingsDir, "ProjectSettings.asset");
        if (!File.Exists(projectSettingsPath))
        {
            File.WriteAllText(projectSettingsPath,
                "%YAML 1.1\n" +
                "%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!129 &1\n" +
                "PlayerSettings:\n" +
                "  productName: Cpp2IL_Output\n" +
                "  applicationIdentifier:\n" +
                "    Android: com.cpp2il.output\n" +
                "    iPhone: com.cpp2il.output\n" +
                "  bundleVersion: 1.0\n" +
                "  apiCompatibilityLevel: 6\n");
        }

        // README
        var readmePath = Path.Combine(unityRoot, "README.txt");
        if (!File.Exists(readmePath))
        {
            File.WriteAllText(readmePath,
                "Cpp2IL Unity Project\n" +
                "====================\n" +
                "\n" +
                "To use this with Unity:\n" +
                "\n" +
                "1. Open this folder with Unity Hub (Add > Add project from disk)\n" +
                "2. Copy the CSharpSource/Assembly-*/ contents into Assets/Scripts/\n" +
                "   OR create a symlink:\n" +
                "     mklink /J Assets\\Scripts ..\\CSharpSource\n" +
                "\n" +
                "The .cs.meta files are already generated for Unity recognition.\n" +
                "Note: The code is reconstructed from IL2CPP bytecode. It will\n" +
                "  likely not compile without manual fixes. See also _BUILD_ASSESSMENT.md\n" +
                "  in the CSharpSource/ directory.\n");
        }
    }

    private static void GenerateUnityMetaFiles(string sourceRoot)
    {
        var csFiles = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);
        foreach (var csFile in csFiles)
        {
            var metaFile = csFile + ".meta";
            if (File.Exists(metaFile))
                continue;
            // Deterministic GUID from path so repeated runs are stable
            var metaGuid = GuidFromString(csFile);
            File.WriteAllText(metaFile,
                $"fileFormatVersion: 2\n" +
                $"guid: {metaGuid}\n" +
                $"MonoImporter:\n" +
                $"  externalReferences: []\n" +
                $"  serializedVersion: 2\n" +
                $"  defaultReferences: []\n" +
                $"  executionOrder: 0\n" +
                $"  icon: {{instanceID: 0}}\n");
        }
    }

    private static string GuidFromString(string input)
    {
        using var md5 = System.Security.Cryptography.MD5.Create();
        var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));
        // Take first 16 bytes as a GUID
        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        return new Guid(guidBytes).ToString("N");
    }

    private static Dictionary<string, StringWriter> BuildOutput(ApplicationAnalysisContext context, string outputRoot, int totalTypes)
    {
        var ret = new Dictionary<string, StringWriter>();
        var typeIndex = 0;
        var buildStart = System.Diagnostics.Stopwatch.StartNew();

        foreach (var assembly in context.Assemblies)
        {
            var asmPath = Path.Combine(outputRoot, assembly.CleanAssemblyName);
            Directory.CreateDirectory(asmPath);

            var asmTypeCount = assembly.TopLevelTypes.Count(t => t is not InjectedTypeAnalysisContext);
            Logger.InfoNewline($"  Processing assembly: {assembly.CleanAssemblyName} ({asmTypeCount} types)", "CSharpSourceOutputFormat");

            foreach (var type in assembly.TopLevelTypes)
            {
                if (type is InjectedTypeAnalysisContext)
                    continue;

                if (TypeFilter != null && !TypeFilter.Any(f => (type.FullName?.Contains(f) ?? false) || type.Name.Contains(f)))
                    continue;

                var path = Path.Combine(asmPath, type.NamespaceAsSubdirs, MiscUtils.CleanPathElement(type.Name + ".cs"));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                var stringWriter = new StringWriter();
                var writer = new IndentedTextWriter(stringWriter, "\t");

                // Write using statements
                WriteUsingStatements(writer, type);

                // Namespace
                if (!string.IsNullOrEmpty(type.Namespace))
                {
                    writer.WriteLine($"namespace {type.Namespace}");
                    writer.WriteLine("{");
                    writer.Indent++;
                }
                else
                {
                    writer.WriteLine("// Type is in global namespace");
                }

                WriteTypeBody(writer, type);

                if (!string.IsNullOrEmpty(type.Namespace))
                {
                    writer.Indent--;
                    writer.WriteLine("}");
                }

                ret[path] = stringWriter;

                typeIndex++;
                if (typeIndex % 50 == 0 || typeIndex == totalTypes)
                    ProgressHelper.Report("  Reconstructing", typeIndex, totalTypes, $"{_totalMethods:N0} methods");
            }
        }

        ProgressHelper.Finish($"  Reconstruction complete in {buildStart.Elapsed.TotalSeconds:F1}s | {_totalMethods:N0} methods processed");

        return ret;
    }

    private static void WriteUsingStatements(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        var usings = new HashSet<string>();

        // Collect namespaces from fields and method parameters
        CollectNamespaces(type, usings);

        // Always include common namespaces
        usings.Add("System");
        usings.Add("System.Collections.Generic");

        var sortedUsings = usings.OrderBy(u => u).ToList();
        foreach (var ns in sortedUsings)
            writer.WriteLine($"using {ns};");

        if (sortedUsings.Count > 0)
            writer.WriteLine();
    }

    private static void CollectNamespaces(TypeAnalysisContext type, HashSet<string> namespaces)
    {
        foreach (var field in type.Fields)
        {
            var ns = field.FieldType.Namespace;
            if (!string.IsNullOrEmpty(ns) && !ns.StartsWith("System"))
                namespaces.Add(ns);
        }

        foreach (var method in type.Methods)
        {
            var retNs = method.ReturnType?.Namespace;
            if (!string.IsNullOrEmpty(retNs) && !retNs!.StartsWith("System") && retNs != "System")
                namespaces.Add(retNs);

            foreach (var param in method.Parameters)
            {
                var paramNs = param.ParameterType.Namespace;
                if (!string.IsNullOrEmpty(paramNs) && !paramNs.StartsWith("System") && paramNs != "System")
                    namespaces.Add(paramNs);
            }
        }

        foreach (var nested in type.NestedTypes)
            CollectNamespaces(nested, namespaces);
    }

    private static void WriteTypeBody(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        // Custom attributes
        WriteCustomAttributes(writer, type);

        // Type declaration
        var keywords = CsFileUtils.GetKeyWordsForType(type);
        writer.Write($"{keywords} {CsFileUtils.GetTypeName(type)}");
        CsFileUtils.WriteInheritanceInfo(type, writer);
        writer.WriteLine();
        writer.WriteLine("{");
        writer.Indent++;

        if (type.IsEnumType)
        {
            WriteEnumBody(writer, type);
        }
        else
        {
            // Nested types first
            foreach (var nested in type.NestedTypes.OrderBy(t => t.Name))
            {
                WriteTypeBody(writer, nested);
                writer.WriteLine();
            }

            // Fields
            WriteFields(writer, type);

            // Properties
            WriteProperties(writer, type);

            // Events
            WriteEvents(writer, type);

            // Constructors
            WriteConstructors(writer, type);

            // Methods
            WriteMethods(writer, type);
        }

        writer.Indent--;
        writer.WriteLine("}");
    }

    private static void WriteEnumBody(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        var enumValues = type.Fields.Where(f => f.IsStatic).ToList();
        for (var i = 0; i < enumValues.Count; i++)
        {
            var field = enumValues[i];
            writer.Write(field.Name);
            if (field.BackingData?.DefaultValue != null)
                writer.Write($" = {field.BackingData.DefaultValue}");
            if (i < enumValues.Count - 1)
                writer.Write(",");
            writer.WriteLine();
        }
    }

    private static void WriteFields(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        var isGen = IsGeneratedClosureType(type);

        foreach (var field in type.Fields.Where(f => !f.IsStatic).OrderBy(f => f.Name))
        {
            WriteCustomAttributes(writer, field);
            var keywords = CsFileUtils.GetKeyWordsForField(field);
            var fname = isGen ? CleanClosureFieldName(field.Name, type) : field.Name;
            writer.Write($"{keywords} {CsFileUtils.GetTypeName(field.FieldType)} {fname}");

            if (field.BackingData?.DefaultValue is { } defaultValue)
            {
                writer.Write(" = ");
                if (defaultValue is string s)
                    writer.Write($"\"{EscapeString(s)}\"");
                else if (defaultValue is char c)
                    writer.Write($"'{c}'");
                else
                    writer.Write(defaultValue);
            }

            writer.WriteLine(";");
        }

        foreach (var field in type.Fields.Where(f => f.IsStatic).OrderBy(f => f.Name))
        {
            WriteCustomAttributes(writer, field);
            var keywords = CsFileUtils.GetKeyWordsForField(field);
            var fname = isGen ? CleanClosureFieldName(field.Name, type) : field.Name;
            writer.Write($"{keywords} {CsFileUtils.GetTypeName(field.FieldType)} {fname}");

            if (field.BackingData?.DefaultValue is { } defaultValue)
            {
                writer.Write(" = ");
                if (defaultValue is string s)
                    writer.Write($"\"{EscapeString(s)}\"");
                else if (defaultValue is char c)
                    writer.Write($"'{c}'");
                else
                    writer.Write(defaultValue);
            }

            writer.WriteLine(";");
        }
    }

    private static void WriteProperties(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        foreach (var prop in type.Properties.OrderBy(p => p.Name))
        {
            WriteCustomAttributes(writer, prop);
            var keywords = CsFileUtils.GetKeyWordsForProperty(prop);
            writer.Write($"{keywords} {CsFileUtils.GetTypeName(prop.PropertyType)} {prop.Name}");
            writer.WriteLine();
            writer.WriteLine("{");
            writer.Indent++;

            if (prop.Getter != null)
                writer.WriteLine("get; ");
            if (prop.Setter != null)
                writer.WriteLine("set; ");

            writer.Indent--;
            writer.WriteLine("}");
        }
    }

    private static void WriteEvents(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        foreach (var evt in type.Events.OrderBy(e => e.Name))
        {
            WriteCustomAttributes(writer, evt);
            var keywords = CsFileUtils.GetKeyWordsForEvent(evt);
            writer.WriteLine($"{keywords} {CsFileUtils.GetTypeName(evt.EventType)} {evt.Name};");
        }
    }

    private static void WriteConstructors(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        foreach (var ctor in type.Methods.Where(m => m.Name == ".ctor" || m.Name == ".cctor").OrderBy(m => m.Parameters.Count))
        {
            var generator = new MethodBodyGenerator(ctor, c => System.Threading.Interlocked.Add(ref _successfulMethods, c), c => System.Threading.Interlocked.Add(ref _failedMethods, c));
            generator.GenerateBody(writer);
            System.Threading.Interlocked.Increment(ref _totalMethods);
        }
    }

    private static void WriteMethods(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        foreach (var method in type.Methods.Where(m => m.Name != ".ctor" && m.Name != ".cctor").OrderBy(m => m.Name))
        {
            var generator = new MethodBodyGenerator(method, c => System.Threading.Interlocked.Add(ref _successfulMethods, c), c => System.Threading.Interlocked.Add(ref _failedMethods, c));
            generator.GenerateBody(writer);
            System.Threading.Interlocked.Increment(ref _totalMethods);
        }
    }

    private static void WriteCustomAttributes(IndentedTextWriter writer, HasCustomAttributes owner)
    {
        CsFileUtils.WriteCustomAttributeStrings(owner, writer, true, true);
    }

    private static string EscapeString(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
    }

    /// <summary>
    /// Writes a build assessment file that evaluates whether the decompiled source could potentially
    /// be compiled, and what would be needed to make it compile.
    /// </summary>
    private void WriteBuildAssessment(ApplicationAnalysisContext context, string outputRoot)
    {
        var assessmentPath = Path.Combine(outputRoot, "_BUILD_ASSESSMENT.md");
        var sb = new StringBuilder();

        sb.AppendLine("# Build Assessment");
        sb.AppendLine();
        sb.AppendLine("This file was automatically generated by Cpp2IL's source reconstruction.");
        sb.AppendLine("It evaluates the feasibility of compiling the reconstructed source code.");
        sb.AppendLine();

        var totalTypes = 0;
        var totalMethods = 0;
        var totalFields = 0;

        foreach (var assembly in context.Assemblies)
        {
            foreach (var type in assembly.TopLevelTypes)
            {
                if (type is InjectedTypeAnalysisContext)
                    continue;

                totalTypes++;
                totalFields += type.Fields.Count;
                totalMethods += type.Methods.Count;
            }
        }

        sb.AppendLine("## Statistics");
        sb.AppendLine();
        sb.AppendLine($"- **Assemblies**: {context.Assemblies.Count}");
        sb.AppendLine($"- **Types**: {totalTypes}");
        sb.AppendLine($"- **Methods**: {totalMethods}");
        sb.AppendLine($"- **Fields**: {totalFields}");
        sb.AppendLine($"- **Methods Successfully Analyzed**: {_successfulMethods}");
        sb.AppendLine($"- **Methods Failed**: {_failedMethods}");
        sb.AppendLine($"- **Analysis Success Rate**: {(totalMethods > 0 ? Math.Round((_successfulMethods / (float)totalMethods) * 100) : 0)}%");
        sb.AppendLine();

        sb.AppendLine("## Compilation Feasibility");
        sb.AppendLine();

        var successRate = totalMethods > 0 ? _successfulMethods / (float)totalMethods : 0;

        if (successRate > 0.9f)
        {
            sb.AppendLine("### HIGH - Likely Compilable");
            sb.AppendLine();
            sb.AppendLine("The source reconstruction is highly complete. Most methods have been successfully");
            sb.AppendLine("decompiled. The generated code should compile with minor manual fixes:");
            sb.AppendLine("- Add missing using statements");
            sb.AppendLine("- Fix any remaining type resolution issues");
            sb.AppendLine("- Add missing interface implementations");
            sb.AppendLine("- Resolve circular dependencies");
        }
        else if (successRate > 0.7f)
        {
            sb.AppendLine("### MEDIUM - Partially Compilable");
            sb.AppendLine();
            sb.AppendLine("A significant portion of the code has been reconstructed. Key obstacles:");
            sb.AppendLine("- Some method bodies have incomplete analysis");
            sb.AppendLine("- Type references may need manual resolution");
            sb.AppendLine("- Generic instantiation may need manual fixing");
            sb.AppendLine("- External dependencies (DLL references) are not included");
        }
        else if (successRate > 0.5f)
        {
            sb.AppendLine("### LOW - Significant Gaps");
            sb.AppendLine();
            sb.AppendLine("While much code has been reconstructed, significant gaps remain:");
            sb.AppendLine("- Many methods have incomplete decompilation");
            sb.AppendLine("- Control flow reconstruction is partial");
            sb.AppendLine("- Type inference is incomplete for some methods");
            sb.AppendLine("- Manual intervention needed for most methods");
        }
        else
        {
            sb.AppendLine("### VERY LOW - Reference Only");
            sb.AppendLine();
            sb.AppendLine("The reconstructed source should be treated as reference material.");
            sb.AppendLine("- Many methods failed decompilation");
            sb.AppendLine("- Consider using the DLL output format for better results");
            sb.AppendLine("- The metadata (types, fields, signatures) is still accurate");
        }

        sb.AppendLine();
        sb.AppendLine("## Recommended Next Steps");
        sb.AppendLine();
        sb.AppendLine("1. **Open in IDE**: Load the .cs files in Visual Studio or Rider");
        sb.AppendLine("2. **Fix compilation errors**: Most errors will be type resolution issues");
        sb.AppendLine("3. **Add Unity references**: Link against UnityEngine.dll and other Unity assemblies");
        sb.AppendLine("4. **Resolve external references**: Some types reference external DLLs");
        sb.AppendLine("5. **Manual review**: Check decompiled logic against game behavior");
        sb.AppendLine();
        sb.AppendLine("## Limitations");
        sb.AppendLine();
        sb.AppendLine("- IL2CPP strips generic type information in some cases");
        sb.AppendLine("- Obfuscated code may have incorrect names");
        sb.AppendLine("- Native/interop methods cannot be decompiled to C#");
        sb.AppendLine("- Some IL patterns have no direct C# equivalent");
        sb.AppendLine("- Metadata version differences may affect accuracy");

        File.WriteAllText(assessmentPath, sb.ToString());
    }

    /// <summary>
    /// True for any compiler-generated closure / state-machine type whose members should be cleaned up
    /// the same way: iterator state machines (<c>&lt;&gt;1__state</c> + <c>&lt;&gt;2__current</c>),
    /// async state machines (<c>&lt;&gt;1__state</c> + <c>&lt;&gt;t__builder</c>), and display classes
    /// that capture the enclosing instance (<c>&lt;&gt;4__this</c>). Hoisted locals and the captured
    /// instance are renamed; the raw state-machine fields are kept declared for valid C#.
    /// </summary>
    private static bool IsGeneratedClosureType(TypeAnalysisContext? type)
    {
        if (type == null) return false;
        var names = new HashSet<string>(type.Fields.Select(f => f.Name));
        if (names.Contains("<>1__state")
            && (names.Contains("<>2__current") || names.Contains("<>3__current") || names.Contains("<>t__builder")))
            return true;
        if (names.Contains("<>4__this")) return true;
        if (names.Any(n => n.StartsWith("<>s__") || n.StartsWith("<>u__") || n.StartsWith("<>3__")))
            return true;
        var t = type.Name ?? "";
        return t.Contains(">d__") || t.Contains("<>c__DisplayClass") || t.Contains("<>c__Iterator");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<TypeAnalysisContext, Dictionary<string, string>> s_hoistedRenameCache = new();

    /// <summary>
    /// Per-type map from original hoisted field name (<c>&lt;name&gt;5__N</c>) to a clean C# name.
    /// Uniqueness is enforced so two hoisted locals that share a C# name in different scopes
    /// (<c>&lt;a&gt;5__2</c>, <c>&lt;a&gt;5__3</c>) don't collapse into a duplicate field; the second
    /// one gets a disambiguating suffix.
    /// </summary>
    private static Dictionary<string, string> GetHoistedRenameMap(TypeAnalysisContext type)
    {
        return s_hoistedRenameCache.GetOrAdd(type, t =>
        {
            var map = new Dictionary<string, string>();
            var used = new HashSet<string>(t.Fields.Select(f => f.Name), StringComparer.Ordinal);
            foreach (var f in t.Fields)
            {
                var m = System.Text.RegularExpressions.Regex.Match(f.Name, @"^<([^>]+)>5__(\d+)$");
                if (!m.Success) continue;
                var baseName = m.Groups[1].Value;
                var n = m.Groups[2].Value;
                var clean = baseName;
                if (!used.Add(clean))
                    clean = $"{baseName}__{n}";
                // If the disambiguated name still collides with an existing field, keep the original.
                if (t.Fields.Any(other => other.Name == clean && other.Name != f.Name))
                    clean = f.Name;
                map[f.Name] = clean;
                used.Add(clean);
            }
            return map;
        });
    }

    /// <summary>
    /// Cleans a closure field name for both declaration and body contexts: <c>&lt;&gt;4__this</c>
    /// (the captured enclosing instance) becomes <c>this</c>, and hoisted locals
    /// <c>&lt;name&gt;5__N</c> become <c>name</c> (disambiguated per type to avoid duplicate fields).
    /// Only affects compiler-generated closure types.
    /// </summary>
    private static string CleanClosureFieldName(string name, TypeAnalysisContext? declaringType)
    {
        if (name == "<>4__this") return "this";
        if (declaringType == null || !IsGeneratedClosureType(declaringType)) return name;
        if (GetHoistedRenameMap(declaringType).TryGetValue(name, out var renamed))
            return renamed;
        return name;
    }

    /// <summary>
    /// Generates C# method bodies from ISIL instructions.
    /// </summary>
    private class MethodBodyGenerator
    {
        private readonly MethodAnalysisContext _method;
        private readonly Action<int> _onSuccess;
        private readonly Action<int> _onFailure;

        // Tracks Unity null-check pattern: classLocal -> receiver local
        private readonly Dictionary<string, string> _unityNullCheckReceivers = new();
        // Tracks which locals are null-check flags (result of [type+0x133] & 0x4)
        private readonly HashSet<string> _nullCheckFlags = new();
        // Instructions that are part of null-check boilerplate and should be suppressed
        private readonly HashSet<int> _boilerplateInstructionIndices = new();
        // Copy propagation aliases: local name -> source name (for eliminating redundant Moves)
        private readonly Dictionary<string, string> _copyAliases = new();
        // Locals that are copies of 'this' (dest of Move where source is 'this')
        private readonly HashSet<string> _thisAliases = new();
        // Locals that hold the captured outer 'this' of a compiler-generated display class
        // (the <>4__this field). They should render as 'this' too.
        private readonly HashSet<string> _outerThisAliases = new();
        // True when the declaring type is a compiler-generated state-machine/display class that
        // captures the enclosing instance in a field named <>4__this.
        private readonly bool _isDisplayClass;
        // Type-based friendly local names: original name → friendly name (e.g. "v28" → "foxo")
        private readonly Dictionary<string, string> _friendlyLocalNames = new();

        // Max number of call arguments to consider before stripping trailing method-info
        // (IL2CPP appends a RuntimeMethod* pointer as the last argument to every call).
        private const int MaxCallArgs = 8;

        // True once _method.AppContext.MethodsByAddress has been cached for quick lookup.
        private Dictionary<ulong, List<MethodAnalysisContext>>? _methodsByAddress;

        // Local-variable names whose definition was a suppressed IL2CPP codegen dispatch call.
        // Subsequent indirect calls through these variables (the resolved function pointer) should
        // also be suppressed since they have no C# equivalent.
        private readonly HashSet<string> _suppressedDispatchResults = new();

        // Cross-block return-value flow: maps each block to the formatted value held by the method's
        // dedicated return local at the block's exit. Used to inline `return returnValue;` where the
        // assignment lives in a predecessor block (the common IL2CPP lowering).
        private LocalVariable? _returnLocal;
        private Dictionary<Instruction, Block>? _instrToBlock;
        private Dictionary<Block, string?>? _returnValueFlow;
        // When the return local is assigned exactly once across the whole method, every
        // `return returnValue;` yields that single value (safe even through join blocks).
        private string? _singleReturnValue;

        // Locals that are provably boolean-valued (IL2CPP stores bool in int locals, so a `flag`
        // compared with `!= 0`/`== 0` everywhere is really a `bool`). Computed per-method.
        private HashSet<LocalVariable>? _booleanLocals;

        private DominatorInfo? _dominatorInfo;
        private Dictionary<Block, NaturalLoop>? _loopsByHeader;

        // Unity types whose methods should be rendered as clean C# calls rather than /* extern */.
        private static readonly HashSet<string> s_knownUnityTypes = new()
        {
            "MonoBehaviour", "GameObject", "Transform", "Component",
            "Animator", "AudioSource", "Renderer", "Collider", "Rigidbody",
            "RectTransform", "Canvas", "Button", "Image", "Text", "Slider",
            "Toggle", "InputField", "ScrollRect", "Dropdown",
            "ParticleSystem", "Light", "Camera", "MeshRenderer",
            "SkinnedMeshRenderer", "LineRenderer", "TrailRenderer",
            "BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider",
            "CharacterController", "NavMeshAgent", "NavMeshObstacle",
            "AudioClip", "AudioMixer", "Material", "Texture2D",
            "Sprite", "SpriteRenderer", "CanvasRenderer",
            "GraphicRaycaster", "EventSystem", "StandaloneInputModule",
            "NavMeshSurface", "OffMeshLink",
            // Unity engine statics
            "Object", "ScriptableObject", "Resources", "SceneManager", "Application",
            "Input", "Random", "Mathf", "Physics", "Physics2D",
            "Time", "Screen", "QualitySettings", "PlayerPrefs",
            "Debug", "GUI", "GL", "Handheld", "SystemInfo",
            "Color", "Vector2", "Vector3", "Vector4", "Quaternion",
            "Matrix4x4", "Rect", "RectInt", "Bounds", "Ray", "RaycastHit",
            "LayerMask", "AnimationCurve", "Keyframe", "Gradient",
            "WaitForSeconds", "WaitForEndOfFrame", "WaitForFixedUpdate",
            "Coroutine", "AsyncOperation",
        };

        public MethodBodyGenerator(MethodAnalysisContext method, Action<int> onSuccess, Action<int> onFailure)
        {
            _method = method;
            _onSuccess = onSuccess;
            _onFailure = onFailure;
            _isDisplayClass = method.DeclaringType?.Fields.Any(f => f.Name == "<>4__this") == true;
        }

        public void GenerateBody(IndentedTextWriter writer)
        {
            CsFileUtils.WriteCustomAttributeStrings(_method, writer, true, true);

            var keywords = CsFileUtils.GetKeyWordsForMethod(_method);

            if (_method.Name is ".ctor" or ".cctor")
                writer.Write($"{keywords} {CsFileUtils.GetTypeName(_method.DeclaringType!)}");
             else
                writer.Write($"{keywords} {CsFileUtils.GetTypeName(_method.ReturnType)} {_method.Name}");

            writer.Write('(');
            writer.Write(CsFileUtils.GetMethodParameterString(_method));
            writer.Write(')');

            if (_method.IsAbstract || _method.RawBytes.Length == 0)
            {
                writer.WriteLine(";");
                writer.WriteLine();
                return;
            }

            writer.WriteLine();
            writer.WriteLine("{");
            writer.Indent++;

            try
            {
                _method.Analyze();
                GenerateFromIsil(writer);
                _onSuccess(1);
            }
            catch (Exception e)
            {
                _onFailure(1);
                writer.WriteLine($"// Decompilation failed: {EscapeString(e.Message)}");
                writer.WriteLine("throw new System.NotImplementedException();");
            }
            finally
            {
                _method.ReleaseAnalysisData();
            }

            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine();
        }

        private void GenerateFromIsil(IndentedTextWriter writer)
        {
            _booleanLocals = null;

            if (_method.ControlFlowGraph == null || _method.ControlFlowGraph.Instructions.Count == 0)
            {
                writer.WriteLine("throw new System.NotImplementedException();");
                return;
            }

            var cfg = _method.ControlFlowGraph;
            _dominatorInfo = new DominatorInfo(cfg);
            _loopsByHeader = ControlFlowStructurer.FindLoopsByHeader(cfg);
            var visitedBlocks = new HashSet<Block>();
            var indentLevel = 0;

            // Pre-scan: detect Unity null-check boilerplate pattern
            DetectUnityNullCheckPatterns(cfg);

            // Pre-scan: aggressive copy propagation for redundant local-to-local moves
            PerformCopyPropagation(cfg);

            // Pre-scan: assign human-readable names based on type
            BuildFriendlyLocalNames(cfg);

            // Pre-scan: classify locals that are provably boolean-valued (IL2CPP stores bool in int
            // locals) so `if (flag != 0)` renders as `if (flag)` and `flag == 0` as `!flag`.
            ComputeBooleanLocals(cfg);

            // Pre-scan: compute return-value flow so `return returnValue;` can be inlined even when
            // the assignment lives in a different (predecessor) block.
            ComputeReturnValueFlow(cfg);

            GenerateBlock(writer, cfg.EntryBlock, visitedBlocks, ref indentLevel);
        }

        private void DetectUnityNullCheckPatterns(ISILControlFlowGraph cfg)
        {
            // Pattern: 
            //   classLocal = receiver  (where classLocal.Type is RuntimeClassTypeAnalysisContext)
            //   flagLocal = [classLocal + 0x133] & 4   (And on MemoryOperand with that offset)
            //   ... CheckEqual(flagLocal, 0) ...  (null check)
            //
            // Also detects:
            //   [classLocal + 0xE0] (type initialization flag)
            //   [classLocal + other_offsets] (IL2CPP metadata accesses)

            var classToLocal = new Dictionary<string, LocalVariable>();

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    // Detect: classLocal = receiver
                    if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                        && instr.Operands[0] is LocalVariable classLocal
                        && classLocal.Type is RuntimeClassTypeAnalysisContext)
                    {
                        var className = FormatLocalName(classLocal);
                        var receiverName = instr.Operands[1] is LocalVariable recv
                            ? FormatLocalName(recv)
                            : FormatOperand(instr.Operands[1]);
                        classToLocal[className] = classLocal;
                        _unityNullCheckReceivers[className] = receiverName;
                        _boilerplateInstructionIndices.Add(instr.Index);
                    }

                    // Detect: flagLocal = And(Memory(classLocal, 0x133), 4)
                    if (instr.OpCode == OpCode.And && instr.Operands.Count >= 3
                        && instr.Operands[0] is LocalVariable flagLocal
                        && instr.Operands[2] is ulong mask && mask == 4
                        && instr.Operands[1] is MemoryOperand mem
                        && mem.Base is LocalVariable baseLocal
                        && baseLocal.Type is RuntimeClassTypeAnalysisContext
                        && mem.Addend == 0x133)
                    {
                        var flagName = FormatLocalName(flagLocal);
                        _nullCheckFlags.Add(flagName);
                        _boilerplateInstructionIndices.Add(instr.Index);
                    }

                    // Detect: any MemoryOperand with RuntimeClassTypeAnalysisContext base (IL2CPP metadata access)
                    // These include [type + 0xE0] (is_initialized), [type + 0x133] (null check flag), etc.
                    MarkMetadataAccessInstructions(instr);
                }
            }
        }

        private void MarkMetadataAccessInstructions(Instruction instr)
        {
            // Only suppress non-comparison metadata accesses
            // Comparison instructions (CheckEqual etc) are handled by FindConditionExpression
            if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                or OpCode.CheckGreater or OpCode.CheckLess
                or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual)
                return;

            foreach (var operand in instr.Operands)
            {
                if (operand is MemoryOperand mem && mem.Base is LocalVariable baseLocal
                    && baseLocal.Type is RuntimeClassTypeAnalysisContext)
                {
                    _boilerplateInstructionIndices.Add(instr.Index);
                }
            }
        }

        /// <summary>
        /// Aggressive copy propagation: eliminates redundant local-to-local Move instructions
        /// that survive the existing Simplifier.InlineLocals pass (which is blocked by
        /// multiply-defined locals at join blocks after phi destruction).
        /// 
        /// This is safe for output purposes because we only propagate when:
        /// 1. Both source and dest are simple LocalVariables (not field refs, not memory)
        /// 2. The source is defined exactly once in the method (no path-dependent values)
        /// 3. The source is not 'this' or 'returnValue'
        /// </summary>
        private void PerformCopyPropagation(ISILControlFlowGraph cfg)
        {
            // Count definitions per local across all blocks
            var definitionCounts = new Dictionary<string, int>();
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                        && instr.Operands[0] is LocalVariable dest
                        && instr.Operands[1] is LocalVariable source)
                    {
                        var destName = dest.Name;
                        definitionCounts.TryGetValue(destName, out var count);
                        definitionCounts[destName] = count + 1;
                    }
                }
            }

            // Also count non-Move definitions (field writes, calls, etc.)
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode == OpCode.Move)
                        continue;
                    if (instr.Destination is LocalVariable dest)
                    {
                        var destName = dest.Name;
                        definitionCounts.TryGetValue(destName, out var count);
                        definitionCounts[destName] = count + 1;
                    }
                }
            }

            // In a compiler-generated state machine the captured enclosing instance lives in the
            // <>4__this field. The native code loads it into a register once (e.g. `mov rbx,[rdi+20h]`)
            // and reuses that register directly, so it surfaces as a local that is used but never
            // defined and whose type equals the <>4__this field type. Alias every such local to
            // 'this' so `local.member` renders as `this.member`.
            if (_isDisplayClass)
            {
                var capturedType = _method.DeclaringType?.Fields
                    .FirstOrDefault(f => f.Name == "<>4__this")?.FieldType;
                if (capturedType != null)
                {
                    foreach (var block in cfg.Blocks)
                    {
                        foreach (var instr in block.Instructions)
                        {
                            foreach (var op in instr.Operands)
                            {
                                var local = op switch
                                {
                                    LocalVariable lv => lv,
                                    FieldReference fr => fr.Local,
                                    MemoryOperand { Base: LocalVariable mb } => mb,
                                    _ => null
                                };
                                if (local == null || local.IsThis || local.Type == null)
                                    continue;
                                if (local.Type.FullName == capturedType.FullName
                                    && !definitionCounts.ContainsKey(local.Name))
                                    _outerThisAliases.Add(local.Name);
                            }
                        }
                    }
                }
            }

            // Find propagatable copies: Move dest, source where:
            // - source has exactly 1 definition (this Move)
            // - dest has exactly 1 definition (this Move)
            // - neither is 'this' or 'returnValue'
            var propagatable = new HashSet<(string dest, string source)>();

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode != OpCode.Move || instr.Operands.Count < 2)
                        continue;

                    // Detect: dest = <displayClass>.<>4__this → the captured outer 'this' in a
                    // compiler-generated state machine. Mark dest as an outer-this alias so later
                    // `dest.member` reads render as `this.member`. The read of <>4__this can be
                    // either a resolved FieldReference or an unresolved offset-based MemoryOperand.
                    if (_isDisplayClass && instr.Operands[0] is LocalVariable outerDest && !outerDest.IsThis
                        && IsCapturedOuterThisRead(instr.Operands[1]))
                    {
                        _outerThisAliases.Add(outerDest.Name);
                        continue;
                    }

                    if (instr.Operands[0] is not LocalVariable dest || instr.Operands[1] is not LocalVariable source)
                        continue;

                    // Detect: dest = this → mark dest as a this-alias
                    if (source.IsThis && !dest.IsThis)
                    {
                        _thisAliases.Add(dest.Name);
                        _boilerplateInstructionIndices.Add(instr.Index);
                        continue;
                    }

                    if (dest.IsThis || source.IsThis || dest.IsReturn || source.IsReturn)
                        continue;

                    var destName = dest.Name;
                    var sourceName = source.Name;

                    // Source must be defined exactly once
                    if (!definitionCounts.TryGetValue(sourceName, out var srcDefs) || srcDefs != 1)
                        continue;

                    // Dest must be defined exactly once
                    if (!definitionCounts.TryGetValue(destName, out var destDefs) || destDefs != 1)
                        continue;

                    propagatable.Add((destName, sourceName));
                }
            }

            // Build transitive alias map
            foreach (var (dest, source) in propagatable)
            {
                // Follow the chain: if source is itself aliased, use its root
                var root = source;
                var visited = new HashSet<string> { dest };
                while (_copyAliases.TryGetValue(root, out var next) && visited.Add(root))
                    root = next;

                _copyAliases[dest] = root;

                // Mark all Move instructions that define 'dest' as boilerplate
                MarkCopyMovesAsBoilerplate(cfg, dest);
            }
        }

        private void MarkCopyMovesAsBoilerplate(ISILControlFlowGraph cfg, string destName)
        {
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                        && instr.Operands[0] is LocalVariable dest
                        && dest.Name == destName
                        && instr.Operands[1] is LocalVariable)
                    {
                        _boilerplateInstructionIndices.Add(instr.Index);
                    }
                }
            }
        }

        /// <summary>
        /// Computes the set of locals that are provably boolean-valued. IL2CPP represents `bool` in
        /// `int` locals, so a local assigned only `true`/`false`/comparison-results/boolean fields
        /// and used only in boolean contexts (`== 0`, `!= 0`, logical ops, conditions) is really a
        /// `bool`. Knowing this lets us render `if (flag != 0)` as `if (flag)` and `flag == 0` as
        /// `!flag`. The analysis is intentionally conservative (a local is only marked if ALL its
        /// defs and ALL its uses are boolean) so it never mis-classifies a genuine integer.
        /// </summary>
        private void ComputeBooleanLocals(ISILControlFlowGraph cfg)
        {
            var defs = new Dictionary<LocalVariable, List<Instruction>>();
            var uses = new Dictionary<LocalVariable, List<Instruction>>();

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.Destination is LocalVariable d)
                    {
                        if (!defs.TryGetValue(d, out var dl))
                            defs[d] = dl = new List<Instruction>();
                        dl.Add(instr);
                    }
                    foreach (var s in instr.Sources)
                    {
                        if (s is LocalVariable u)
                        {
                            if (!uses.TryGetValue(u, out var ul))
                                uses[u] = ul = new List<Instruction>();
                            ul.Add(instr);
                        }
                    }
                }
            }

            var set = new HashSet<LocalVariable>();
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var kv in defs)
                {
                    var local = kv.Key;
                    var defOk = kv.Value.All(d => DefIsBoolean(d, set));
                    var useOk = !uses.TryGetValue(local, out var ul) || ul.All(u => UseIsBoolean(u, local, set));
                    var want = defOk && useOk;
                    if (want && !set.Contains(local))
                    {
                        set.Add(local);
                        changed = true;
                    }
                    else if (!want && set.Contains(local))
                    {
                        set.Remove(local);
                        changed = true;
                    }
                }
            }

            _booleanLocals = set;
        }

        private bool DefIsBoolean(Instruction instr, HashSet<LocalVariable> set)
        {
            return instr.OpCode switch
            {
                OpCode.Move => OperandIsBoolExpr(instr.Operands.Count > 1 ? instr.Operands[1] : null, set),
                OpCode.CheckEqual or OpCode.CheckNotEqual or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual => true,
                OpCode.Not => true,
                OpCode.And or OpCode.Or or OpCode.Xor =>
                    OperandIsBoolExpr(instr.Operands.Count > 1 ? instr.Operands[1] : null, set)
                    && OperandIsBoolExpr(instr.Operands.Count > 2 ? instr.Operands[2] : null, set),
                OpCode.Call => CallReturnsBool(instr),
                _ => false
            };
        }

        private bool OperandIsBoolExpr(object? operand, HashSet<LocalVariable> set)
        {
            if (operand == null)
                return false;
            if (operand is bool)
                return true;
            if (IsBooleanZero(operand))
                return true;
            if (operand is LocalVariable lv && set.Contains(lv))
                return true;
            if (IsBooleanType(operand))
                return true;
            if (operand is MemoryOperand mem && mem.Base is LocalVariable baseLocal)
            {
                var type = baseLocal.Type ?? (baseLocal.IsThis ? _method.DeclaringType : null);
                if (type != null)
                {
                    var field = FindFieldByOffset(type, mem.Addend);
                    if (field?.FieldType?.Name == "Boolean")
                        return true;
                }
            }
            return false;
        }

        private static bool CallReturnsBool(Instruction instr)
        {
            if (instr.Operands.Count < 1)
                return false;
            return instr.Operands[0] switch
            {
                MethodAnalysisContext m => m.ReturnType?.Name == "Boolean",
                _ => false
            };
        }

        private static bool UseIsBoolean(Instruction instr, LocalVariable local, HashSet<LocalVariable> set)
        {
            if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual or OpCode.CheckGreater or OpCode.CheckLess
                or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual)
                return true;
            if (instr.OpCode == OpCode.Not)
                return true;
            if (instr.OpCode == OpCode.ConditionalJump)
                return true;
            // A local used as the source of a value-preserving copy or logical op keeps its
            // boolean-ness, so it's a boolean use even before the destination is classified.
            // (Arithmetic ops — Add/Sub/Mul/Div/Shift — are deliberately excluded so genuine
            // integers used in math are never swept into the boolean set.)
            if (instr.OpCode == OpCode.Move || instr.OpCode is OpCode.And or OpCode.Or or OpCode.Xor)
            {
                if (ReferenceEquals(instr.Destination, local))
                    return instr.Destination is LocalVariable d && (set.Contains(d) || IsBooleanType(d));
                return true;
            }
            return false;
        }

        /// <summary>
        /// Computes, for each basic block, the value held by the method's dedicated return local at
        /// the block's exit. This lets us inline `return returnValue;` even when the assignment to
        /// the return local happens in a different (predecessor) block, which is how IL2CPP lowers
        /// many returns.
        ///
        /// Merge blocks (multiple predecessors with differing values) are left as null so the
        /// original `return returnValue;` is preserved rather than emitting a wrong constant.
        /// </summary>
        private void ComputeReturnValueFlow(ISILControlFlowGraph cfg)
        {
            LocalVariable? ret = null;
            var instrToBlock = new Dictionary<Instruction, Block>();
            var returnLocals = new HashSet<LocalVariable>();
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    instrToBlock[instr] = block;
                    if (instr.Destination is LocalVariable d && d.IsReturn)
                        returnLocals.Add(d);
                    // The return local is the operand of any `return` instruction. Using the operand
                    // (rather than relying on IsReturn) is more robust across IL2CPP lowering styles.
                    if (instr.OpCode == OpCode.Return && instr.Operands.Count > 0
                        && instr.Operands[0] is LocalVariable rl)
                        returnLocals.Add(rl);
                }
            }

            // Use the single distinct return local. IL2CPP funnels every return through one local;
            // if several distinct locals appear (rare), bail out and keep `return returnValue;`.
            if (returnLocals.Count == 1)
                ret = returnLocals.First();

            if (ret == null)
                return;

            _returnLocal = ret;
            _instrToBlock = instrToBlock;

            // If the return local is defined exactly once in the whole method, that value is what
            // every return yields - safe even across join blocks.
            var defCount = 0;
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (_boilerplateInstructionIndices.Contains(instr.Index))
                        continue;
                    if (instr.Destination is LocalVariable d && d == ret)
                    {
                        var rhs = FormatReturnRhs(instr);
                        if (rhs != null)
                        {
                            defCount++;
                            _singleReturnValue = rhs;
                        }
                    }
                }
            }
            if (defCount != 1)
                _singleReturnValue = null;

            var flow = new Dictionary<Block, string?>();
            var changed = true;
            var guard = 0;
            while (changed && guard++ < cfg.Blocks.Count * 4 + 16)
            {
                changed = false;
                foreach (var block in cfg.Blocks)
                {
                    string? val = null;
                    var hasOwnDef = false;

                    // Last (non-boilerplate) assignment to the return local within this block wins.
                    foreach (var instr in block.Instructions)
                    {
                        if (_boilerplateInstructionIndices.Contains(instr.Index))
                            continue;
                        if (instr.Destination is LocalVariable dest && dest == ret)
                        {
                            var rhs = FormatReturnRhs(instr);
                            if (rhs != null)
                            {
                                val = rhs;
                                hasOwnDef = true;
                            }
                        }
                    }

                    // No own definition: inherit from predecessors. If there's exactly one, or if
                    // every predecessor agrees on the same (non-null) value, use it. Disagreement
                    // (a real phi) leaves it null so `return returnValue;` is preserved.
                    if (!hasOwnDef && block.Predecessors.Count > 0)
                    {
                        string? common = null;
                        var allSame = true;
                        foreach (var pred in block.Predecessors)
                        {
                            flow.TryGetValue(pred, out var pv);
                            if (pv == null)
                            {
                                allSame = false;
                                break;
                            }
                            if (common == null)
                                common = pv;
                            else if (common != pv)
                            {
                                allSame = false;
                                break;
                            }
                        }
                        if (allSame)
                            val = common;
                    }

                    if (!flow.TryGetValue(block, out var old) || old != val)
                    {
                        flow[block] = val;
                        changed = true;
                    }
                }
            }

            _returnValueFlow = flow;
        }

        private void GenerateBlock(IndentedTextWriter writer, Block block, HashSet<Block> visitedBlocks, ref int indentLevel, Block? stopBlock = null)
        {
            if (block == stopBlock)
                return;

            if (!visitedBlocks.Add(block))
                return;

            var indent = GetIndent(indentLevel);

            // Find the comparison instruction that feeds the ConditionalJump (if any)
            Instruction? redundantComparison = null;
            var lastInstr = block.Instructions.LastOrDefault();
            if (lastInstr?.OpCode == OpCode.ConditionalJump && block.Successors.Count >= 2)
            {
                redundantComparison = FindFeedingComparison(block);
            }

            // Return value inlining: detect "returnValue = expr; return returnValue;" pattern
            if (lastInstr?.OpCode == OpCode.Return
                && lastInstr.Operands.Count > 0 && lastInstr.Operands[0] is LocalVariable retLocal)
            {
                if (block.Instructions.Count < 2)
                    return;

                // Find the instruction that assigns to the return variable
                for (var j = block.Instructions.Count - 2; j >= 0; j--)
                {
                    var prevInstr = block.Instructions[j];
                    if (prevInstr.OpCode == OpCode.Move && prevInstr.Operands.Count >= 2
                        && prevInstr.Operands[0] is LocalVariable destLocal
                        && destLocal == retLocal
                        && prevInstr.Operands[1] is LocalVariable srcLocal)
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"return {FormatOperand(srcLocal)};");
                        return;
                    }
                    // Also handle Call that assigns to return variable
                    if (prevInstr.OpCode is OpCode.Call or OpCode.Newobj
                        && prevInstr.Operands.Count >= 1
                        && prevInstr.Operands[0] is LocalVariable callDest
                        && callDest == retLocal)
                    {
                        // Emit the call and return
                        GenerateInstruction(writer, prevInstr, ref indentLevel);
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"return {FormatOperand(callDest)};");
                        return;
                    }
                }
            }

            // Check if this block is a natural loop header
            if (_loopsByHeader != null && _loopsByHeader.TryGetValue(block, out var naturalLoop)
                && !visitedBlocks.Contains(naturalLoop.BackEdgeBlock)
                && lastInstr?.OpCode == OpCode.ConditionalJump && block.Successors.Count >= 2)
            {
                var bodySucc = block.Successors.FirstOrDefault(s => naturalLoop.LoopBody.Contains(s));
                var exitSucc = block.Successors.FirstOrDefault(s => !naturalLoop.LoopBody.Contains(s));
                if (bodySucc != null && exitSucc != null)
                {
                    var loopConditionExpr = FindConditionExpression(block);
                    if (loopConditionExpr != null)
                    {
                        Block? jumpTarget = lastInstr.Operands.Count > 0 && lastInstr.Operands[0] is Block bt ? bt : null;
                        var loopCond = jumpTarget == exitSucc ? NegateConditionExpression(block) : loopConditionExpr;

                        // Emit loop header instructions (excluding redundant comparison and the conditional jump)
                        foreach (var instruction in block.Instructions)
                        {
                            if (instruction == redundantComparison) continue;
                            if (_boilerplateInstructionIndices.Contains(instruction.Index)) continue;
                            if (instruction == lastInstr) continue;
                            GenerateInstruction(writer, instruction, ref indentLevel);
                        }

                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"while ({loopCond})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;

                        GenerateBlock(writer, bodySucc, visitedBlocks, ref indentLevel, exitSucc);

                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");

                        if (exitSucc != stopBlock && !visitedBlocks.Contains(exitSucc) && exitSucc != _method.ControlFlowGraph!.ExitBlock)
                            GenerateBlock(writer, exitSucc, visitedBlocks, ref indentLevel, stopBlock);

                        return;
                    }
                }
            }

            foreach (var instruction in block.Instructions)
            {
                if (instruction == redundantComparison)
                    continue;
                if (_boilerplateInstructionIndices.Contains(instruction.Index))
                    continue;
                GenerateInstruction(writer, instruction, ref indentLevel);
            }

            if (lastInstr?.OpCode == OpCode.ConditionalJump && block.Successors.Count >= 2)
            {
                var conditionExpr = FindConditionExpression(block);
                if (conditionExpr != null)
                {
                    // Read the actual jump target from the ConditionalJump instruction's operand.
                    // The CFG successor ordering is inconsistent (sometimes Successors[0] = fall-through,
                    // sometimes Successors[0] = jump target), so we must read the operand directly.
                    Block? trueBlock = null;
                    Block? falseBlock = null;
                    if (lastInstr.Operands.Count > 0 && lastInstr.Operands[0] is Block jumpTarget)
                    {
                        trueBlock = jumpTarget;
                        falseBlock = block.Successors.FirstOrDefault(s => s != jumpTarget);
                    }
                    if (trueBlock == null || falseBlock == null)
                    {
                        trueBlock = block.Successors.Count > 1 ? block.Successors[1] : block.Successors[0];
                        falseBlock = block.Successors[0];
                    }

                    // C# `this` can never be null, so IL2CPP's injected `this == null` / `this != null`
                    // guards are always-dead boilerplate. Drop the conditional and keep only the
                    // reachable branch.
                    if (conditionExpr == "this == null")
                    {
                        if (!visitedBlocks.Contains(falseBlock))
                            GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }
                    if (conditionExpr == "this != null")
                    {
                        if (!visitedBlocks.Contains(trueBlock))
                            GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    // Post-dominator merge block
                    Block? mergeBlock = null;
                    if (_dominatorInfo != null && _dominatorInfo.ImmediatePostDominators.TryGetValue(block, out var ipdom))
                    {
                        if (ipdom != _method.ControlFlowGraph!.ExitBlock && ipdom != trueBlock && ipdom != falseBlock)
                            mergeBlock = ipdom;
                    }

                    // Simplification: if true block is effectively empty, negate condition
                    var trueBlockEmpty = IsBlockEffectivelyEmpty(trueBlock);
                    var falseBlockEmpty = IsBlockEffectivelyEmpty(falseBlock);

                    if (trueBlockEmpty && falseBlockEmpty)
                    {
                        // Both blocks empty - skip to merge block
                        if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    // Constant condition folding: if (true) / if (false)
                    if (conditionExpr == "true")
                    {
                        if (trueBlockEmpty)
                        {
                            if (!visitedBlocks.Contains(falseBlock))
                                GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        }
                        else
                        {
                            GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, stopBlock);
                        }
                        return;
                    }
                    if (conditionExpr == "false")
                    {
                        if (!falseBlockEmpty && !visitedBlocks.Contains(falseBlock))
                        {
                            GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        }
                        return;
                    }

                    // Guard-clause optimization: when the true branch is just a single early exit
                    // (return/continue/break) and the false branch holds the real logic, emit the
                    // guard first and then the false body inline - this removes the degenerate
                    // `if (cond) { return; } else { ... }` wrapper Unity's null-check pattern leaves.
                    if (!trueBlockEmpty && !falseBlockEmpty && IsSingleEarlyExit(trueBlock))
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"if ({conditionExpr})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");
                        if (!visitedBlocks.Contains(falseBlock))
                            GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    if (trueBlockEmpty && !visitedBlocks.Contains(falseBlock))
                    {
                        var negatedCondition = NegateConditionExpression(block);
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"if ({negatedCondition})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");

                        if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    if (!trueBlockEmpty && falseBlockEmpty)
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"if ({conditionExpr})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");

                        if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    writer.Write(GetIndent(indentLevel));
                    writer.WriteLine($"if ({conditionExpr})");
                    writer.Write(GetIndent(indentLevel));
                    writer.WriteLine("{");
                    indentLevel++;
                    GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                    indentLevel--;
                    writer.Write(GetIndent(indentLevel));
                    writer.WriteLine("}");

                    if (!falseBlockEmpty && !visitedBlocks.Contains(falseBlock))
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("else");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");
                    }

                    if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                        GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                    return;
                }
            }

            foreach (var successor in block.Successors)
            {
                if (successor != _method.ControlFlowGraph!.ExitBlock && successor != stopBlock && !visitedBlocks.Contains(successor))
                    GenerateBlock(writer, successor, visitedBlocks, ref indentLevel, stopBlock);
            }
        }

        private bool IsBlockEffectivelyEmpty(Block block)
        {
            foreach (var instr in block.Instructions)
            {
                if (instr.OpCode == OpCode.Nop) continue;
                if (_boilerplateInstructionIndices.Contains(instr.Index)) continue;
                if (instr.OpCode is OpCode.Jump or OpCode.Return or OpCode.ShiftStack) continue;
                if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                    && instr.Operands[0] is LocalVariable dest && instr.Operands[1] is LocalVariable src
                    && _copyAliases.ContainsKey(FormatLocalName(dest))) continue;
                return false;
            }
            return true;
        }

        /// <summary>
        /// True when a block consists solely of a single early-exit statement (return/continue/break),
        /// possibly wrapped in boilerplate. Used by the guard-clause optimization.
        /// </summary>
        private bool IsSingleEarlyExit(Block block)
        {
            var realInstrs = block.Instructions
                .Where(instr => !_boilerplateInstructionIndices.Contains(instr.Index)
                                && instr.OpCode != OpCode.Nop)
                .ToList();

            if (realInstrs.Count != 1)
                return false;

            var instr = realInstrs[0];
            return instr.OpCode == OpCode.Return
                   || (instr.OpCode == OpCode.Jump && instr.Operands.Count > 0 && instr.Operands[0] is Block);
        }

        private string NegateConditionExpression(Block block)
        {
            for (var i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var instr = block.Instructions[i];
                if (instr.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual
                    or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual))
                    continue;

                if (instr.Operands.Count < 3)
                    continue;

                var left = FormatOperand(instr.Operands[1]);
                var right = FormatOperand(instr.Operands[2]);

                // Unity null-check pattern negation
                if (instr.Operands[1] is LocalVariable checkLocal && _nullCheckFlags.Contains(FormatLocalName(checkLocal))
                    && IsZeroComparison(instr.Operands[2]))
                {
                    var receiverName = _unityNullCheckReceivers.Values.FirstOrDefault();
                    if (receiverName != null)
                    {
                        if (instr.OpCode == OpCode.CheckEqual)
                            return $"{receiverName} == null";
                        else
                            return $"{receiverName} != null";
                    }
                }

                // IL2CPP metadata access pattern negation
                if (instr.Operands[1] is MemoryOperand metaMem && metaMem.Base is LocalVariable metaBase
                    && metaBase.Type is RuntimeClassTypeAnalysisContext
                    && IsZeroComparison(instr.Operands[2]))
                {
                    if (instr.OpCode == OpCode.CheckNotEqual)
                        return "false";
                    else
                        return "true";
                }

                if (IsZeroComparison(instr.Operands[2]) && IsLikelyReferenceType(instr.Operands[1]))
                    right = "null";
                else if (IsZeroComparison(instr.Operands[1]) && IsLikelyReferenceType(instr.Operands[2]))
                    left = "null";

                var op = instr.OpCode switch
                {
                    OpCode.CheckEqual => "!=",
                    OpCode.CheckNotEqual => "==",
                    OpCode.CheckGreater => "<=",
                    OpCode.CheckLess => ">=",
                    OpCode.CheckGreaterOrEqual => "<",
                    OpCode.CheckLessOrEqual => ">",
                    _ => "?"
                };

                return $"{left} {op} {right}";
            }

            return "true";
        }

        private Instruction? FindFeedingComparison(Block block)
        {
            for (var i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var instr = block.Instructions[i];
                if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                    or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual)
                {
                    if (instr.Operands.Count >= 3 && instr.Operands[0] is LocalVariable condVar)
                    {
                        return instr;
                    }
                }
            }
            return null;
        }

        private string? FindConditionExpression(Block block)
        {
            for (var i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var instr = block.Instructions[i];
                if (instr.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual
                    or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual))
                    continue;

                if (instr.Operands.Count < 3)
                    continue;

                // Boolean field/local pattern: boolExpr == 0 -> !boolExpr, boolExpr != 0 -> boolExpr
                // (handles both operand orders, e.g. `0 == flag`).
                if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual)
                {
                    object? boolOp = null;
                    object? zeroOp = null;
                    if (IsBooleanOperand(instr.Operands[1]) && IsBooleanZero(instr.Operands[2]))
                    {
                        boolOp = instr.Operands[1];
                        zeroOp = instr.Operands[2];
                    }
                    else if (IsBooleanOperand(instr.Operands[2]) && IsBooleanZero(instr.Operands[1]))
                    {
                        boolOp = instr.Operands[2];
                        zeroOp = instr.Operands[1];
                    }

                    if (boolOp != null)
                    {
                        var boolVal = GetBooleanZeroValue(zeroOp!);
                        var fieldExpr = FormatOperand(boolOp);

                        if (instr.OpCode == OpCode.CheckEqual)
                            return boolVal ? fieldExpr : $"!{fieldExpr}";
                        else
                            return boolVal ? $"!{fieldExpr}" : fieldExpr;
                    }
                }

                var left = FormatOperand(instr.Operands[1]);
                var right = FormatOperand(instr.Operands[2]);

                // Unity null-check pattern: flag == 0 -> receiver != null, flag != 0 -> receiver == null
                if (instr.Operands[1] is LocalVariable checkLocal && _nullCheckFlags.Contains(FormatLocalName(checkLocal))
                    && IsZeroComparison(instr.Operands[2]))
                {
                    var receiverName = _unityNullCheckReceivers.Values.FirstOrDefault();
                    if (receiverName != null)
                    {
                        if (instr.OpCode == OpCode.CheckEqual)
                            return $"{receiverName} != null";
                        else
                            return $"{receiverName} == null";
                    }
                }

                // IL2CPP metadata access pattern: [type + 0xE0] != 0 → always true (skip the check)
                if (instr.Operands[1] is MemoryOperand metaMem && metaMem.Base is LocalVariable metaBase
                    && metaBase.Type is RuntimeClassTypeAnalysisContext
                    && IsZeroComparison(instr.Operands[2]))
                {
                    // This is an IL2CPP internal type-check — always true in managed code
                    if (instr.OpCode == OpCode.CheckNotEqual)
                        return "true";
                    else
                        return "false";
                }

                // Null check for reference types
                if (IsZeroComparison(instr.Operands[2]) && IsLikelyReferenceType(instr.Operands[1]))
                    right = "null";
                else if (IsZeroComparison(instr.Operands[1]) && IsLikelyReferenceType(instr.Operands[2]))
                    left = "null";

                // Constant int comparisons fold to a literal bool (e.g. 0 == 0 -> true).
                if (IsIntConstant(instr.Operands[1]) && IsIntConstant(instr.Operands[2]))
                    return CompareConstants(instr.OpCode, instr.Operands[1], instr.Operands[2]) ? "true" : "false";

                var op = instr.OpCode switch
                {
                    OpCode.CheckEqual => "==",
                    OpCode.CheckNotEqual => "!=",
                    OpCode.CheckGreater => ">",
                    OpCode.CheckLess => "<",
                    OpCode.CheckGreaterOrEqual => ">=",
                    OpCode.CheckLessOrEqual => "<=",
                    _ => "?"
                };

                return $"{left} {op} {right}";
            }

            return null;
        }

        private void GenerateInstruction(IndentedTextWriter writer, Instruction instruction, ref int indentLevel)
        {
            var indent = GetIndent(indentLevel);

            switch (instruction.OpCode)
            {
                case OpCode.Nop:
                    break;

                case OpCode.Invalid:
                case OpCode.NotImplemented:
                    break;

                case OpCode.Move when instruction.Operands.Count >= 2:
                    WriteMove(writer, instruction, indent);
                    break;

                case OpCode.Call:
                case OpCode.CallVoid:
                    WriteCall(writer, instruction, indent);
                    break;

                case OpCode.Return:
                    WriteReturn(writer, instruction, indent);
                    break;

                case OpCode.Newobj:
                    WriteNewobj(writer, instruction, indent);
                    break;

                case OpCode.Add:
                case OpCode.Subtract:
                case OpCode.Multiply:
                case OpCode.Divide:
                case OpCode.ShiftLeft:
                case OpCode.ShiftRight:
                case OpCode.And:
                case OpCode.Or:
                case OpCode.Xor:
                    WriteBinaryOp(writer, instruction, indent);
                    break;

                case OpCode.Not:
                case OpCode.Negate:
                    WriteUnaryOp(writer, instruction, indent);
                    break;

                case OpCode.CheckEqual:
                case OpCode.CheckGreater:
                case OpCode.CheckLess:
                case OpCode.CheckNotEqual:
                case OpCode.CheckGreaterOrEqual:
                case OpCode.CheckLessOrEqual:
                    WriteComparison(writer, instruction, indent);
                    break;

                case OpCode.Jump:
                case OpCode.ConditionalJump:
                    break;

                case OpCode.ShiftStack:
                    break;

                default:
                    break;
            }
        }

        private void WriteMove(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            var dest = FormatOperand(instruction.Operands[0]);
            var src = FormatOperand(instruction.Operands[1]);

            // Skip no-op self-assignments (e.g. `this = this;`, `x = x;`) - these are IL2CPP
            // register-allocation artifacts with no semantic effect.
            if (dest == src)
                return;

            // Suppress IL2CPP class metadata assignment: typeof(T) = receiver (classLocal assignment)
            if (instruction.Operands[0] is LocalVariable destLocal
                && destLocal.Type is RuntimeClassTypeAnalysisContext)
                return;

            // Boolean assignment: field = 0 -> field = false, any non-zero -> field = true
            if (IsBooleanType(instruction.Operands[0]) && IsNonNegativeInt(instruction.Operands[1]))
            {
                var boolStr = IsZero(instruction.Operands[1]) ? "false" : "true";
                writer.Write(indent);
                writer.WriteLine($"{dest} = {boolStr};");
                return;
            }

            writer.Write(indent);
            writer.WriteLine($"{dest} = {src};");
        }

        private static bool IsZeroOrOne(object operand)
        {
            return operand switch
            {
                ulong ul => ul <= 1,
                uint ui => ui <= 1,
                int i => i is 0 or 1,
                long l => l is 0 or 1,
                _ => false
            };
        }

        private static bool IsNonNegativeInt(object operand)
        {
            return operand switch
            {
                ulong => true,
                uint => true,
                int i => i >= 0,
                long l => l >= 0,
                _ => false
            };
        }

        private static bool IsZero(object operand)
        {
            return operand switch
            {
                ulong ul => ul == 0,
                uint ui => ui == 0,
                int i => i == 0,
                long l => l == 0,
                _ => false
            };
        }

        private void WriteCall(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 1)
                return;

            var target = instruction.Operands[0];
            string? callExpr = null;

            if (target is MethodAnalysisContext method)
            {
                var methodName = method.Name;
                var typeName = method.DeclaringType?.Name ?? "";

                if (methodName == ".ctor")
                {
                    if (instruction.OpCode == OpCode.Call)
                    {
                        var dest = FormatOperand(instruction.Operands[1]);
                        var argsStart = 2;
                        var args = new List<string>();
                        for (var i = argsStart; i < instruction.Operands.Count; i++)
                            args.Add(FormatOperand(instruction.Operands[i]));
                        writer.Write(indent);
                        writer.WriteLine($"{dest} = new {typeName}({string.Join(", ", args)});");
                    }
                    return;
                }

                // Property getter: get_Foo() → .Foo
                if (method.IsStatic == false && instruction.Operands.Count > 2)
                {
                    var semantics = ((IMethodInfoProvider)method).MethodSemantics;
                    if (semantics == MethodSemantics.Getter)
                    {
                        var receiver = FormatOperand(instruction.Operands[2]);
                        var propName = methodName[(methodName.IndexOf('_') + 1)..];
                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {receiver}.{propName};");
                        }
                        return;
                    }

                    // Property setter: set_Foo(value) → .Foo = value
                    if (semantics == MethodSemantics.Setter)
                    {
                        var receiver = FormatOperand(instruction.Operands[2]);
                        var propName = methodName[(methodName.IndexOf('_') + 1)..];
                        var value = instruction.Operands.Count > 3 ? FormatOperand(instruction.Operands[3]) : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{receiver}.{propName} = {value};");
                        return;
                    }

                    // Event add/remove: add_Event(handler) → += handler / remove_Event(handler) → -= handler
                    if (semantics == MethodSemantics.AddOn)
                    {
                        var receiver = FormatOperand(instruction.Operands[2]);
                        var eventName = methodName[(methodName.IndexOf('_') + 1)..];
                        var handler = instruction.Operands.Count > 3 ? FormatOperand(instruction.Operands[3]) : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{receiver}.{eventName} += {handler};");
                        return;
                    }
                    if (semantics == MethodSemantics.RemoveOn)
                    {
                        var receiver = FormatOperand(instruction.Operands[2]);
                        var eventName = methodName[(methodName.IndexOf('_') + 1)..];
                        var handler = instruction.Operands.Count > 3 ? FormatOperand(instruction.Operands[3]) : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{receiver}.{eventName} -= {handler};");
                        return;
                    }
                }

                // Static property getter: get_Foo() → ClassName.Foo
                if (method.IsStatic)
                {
                    var semantics = ((IMethodInfoProvider)method).MethodSemantics;
                    if (semantics == MethodSemantics.Getter)
                    {
                        var propName = methodName[(methodName.IndexOf('_') + 1)..];
                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {typeName}.{propName};");
                        }
                        return;
                    }
                    if (semantics == MethodSemantics.Setter)
                    {
                        var propName = methodName[(methodName.IndexOf('_') + 1)..];
                        var value = instruction.Operands.Count > 2 ? FormatOperand(instruction.Operands[2]) : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{typeName}.{propName} = {value};");
                        return;
                    }
                }

                // Unity operator methods: op_Equality → ==, op_Inequality → !=, etc.
                if (method.IsStatic && s_operatorMethods.TryGetValue(methodName, out var op))
                {
                    var argsStart = instruction.OpCode == OpCode.Call ? 3 : 2;
                    if (instruction.Operands.Count >= argsStart + 1)
                    {
                        var leftOp = instruction.Operands[argsStart];
                        var rightOp = instruction.Operands[argsStart + 1];
                        var left = FormatOperand(leftOp);
                        var right = FormatOperand(rightOp);

                        // Constant folding for comparison operators, and identity folding
                        // (x == x, x != x, ...). IL2CPP lowers `this == null` style null-checks
                        // and boolean guards into op_Equality/op_Inequality on constants.
                        if (instruction.OpCode == OpCode.Call && s_comparisonOps.Contains(op)
                            && ((IsIntConstant(leftOp) && IsIntConstant(rightOp))
                                || (leftOp is LocalVariable la && rightOp is LocalVariable ra && la.Name == ra.Name)))
                        {
                            var folded = la_ReferencesEqual(leftOp, rightOp)
                                ? op is "==" or ">=" or "<="
                                : CompareConstants(OperatorToOpCode(op), leftOp, rightOp);
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {(folded ? "true" : "false")};");
                            return;
                        }

                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {left} {op} {right};");
                        }
                        else
                        {
                            writer.Write(indent);
                            writer.WriteLine($"{left} {op} {right};");
                        }
                        return;
                    }
                }

                // Unary operator methods
                if (method.IsStatic && s_unaryOperatorMethods.TryGetValue(methodName, out var unaryOp))
                {
                    var argsStart = instruction.OpCode == OpCode.Call ? 3 : 2;
                    if (instruction.Operands.Count >= argsStart + 1)
                    {
                        var operand = FormatOperand(instruction.Operands[argsStart]);
                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {unaryOp}{operand};");
                        }
                        else
                        {
                            writer.Write(indent);
                            writer.WriteLine($"{unaryOp}{operand};");
                        }
                        return;
                    }
                }

                if (method.IsStatic)
                    callExpr = $"{typeName}.{methodName}";
                else if (instruction.Operands.Count > 2)
                {
                    var receiver = FormatOperand(instruction.Operands[2]);
                    // When receiver is a literal/constant (0, 1, null, hex), IL2CPP lost track of the
                    // object - it should be 'this' (or a copy of it). A numeric literal can never be a
                    // valid C# method receiver.
                    if (IsConstantReceiver(receiver))
                        callExpr = $"this.{methodName}";
                    else
                        callExpr = $"{receiver}.{methodName}";
                }
                else
                    callExpr = $"this.{methodName}";
            }
            else if (target is Block blockTarget)
            {
                callExpr = $"Block_{blockTarget.ID}";
            }
            else
            {
                // Resolve known managed methods called through native function pointers or addresses.
                if (target is ulong knownMethodAddr
                    && _method.AppContext.MethodsByAddress.TryGetValue(knownMethodAddr, out var _candidates)
                    && _candidates.Count > 0)
                {
                    var candMethod = _candidates[0];
                    var receiverIdx = instruction.OpCode == OpCode.Call ? 2 : 1;
                    if (_candidates.Count > 1 && instruction.Operands.Count > receiverIdx && instruction.Operands[receiverIdx] is LocalVariable recvVar && recvVar.Type != null)
                    {
                        var matched = _candidates.FirstOrDefault(c => ReferenceEquals(c.DeclaringType, recvVar.Type));
                        if (matched != null)
                            candMethod = matched;
                    }

                    var candTypeName = candMethod.DeclaringType?.Name ?? "?";
                    var candMethodName = candMethod.Name;

                    if (candMethod.IsStatic)
                        callExpr = $"{candTypeName}.{candMethodName}";
                    else if (instruction.Operands.Count > receiverIdx)
                    {
                        var receiver = FormatOperand(instruction.Operands[receiverIdx]);
                        if (IsConstantReceiver(receiver))
                            callExpr = $"this.{candMethodName}";
                        else
                            callExpr = $"{receiver}.{candMethodName}";
                    }
                    else
                        callExpr = $"this.{candMethodName}";
                }

                if (callExpr == null)
                {
                    // Primary check: pattern-based detection of IL2CPP infrastructure indirect calls.
                    // These calls always pass a RuntimeMethod* local or 0 as the first argument.
                    var firstArgIdx = instruction.OpCode == OpCode.Call ? 3 : 1;
                    var firstArg = instruction.Operands.Count > firstArgIdx ? instruction.Operands[firstArgIdx] : null;
                    var firstArgIsInfra = firstArg switch
                    {
                        TypeAnalysisContext => true,
                        LocalVariable { Name: "Il2CppMethodInfo" or "methodInfo" } => true,
                        int i when i is >= 0 and <= 100 => true,
                        uint ui when ui <= 100 => true,
                        long l when l is >= 0 and <= 100 => true,
                        ulong ul when ul <= 100 => true,
                        _ => false
                    };

                    if (firstArgIsInfra)
                    {
                        _boilerplateInstructionIndices.Add(instruction.Index);
                        if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable trackDest)
                            _suppressedDispatchResults.Add(trackDest.Name);
                        return;
                    }

                    // Fallback: check if ANY argument indicates infrastructure.
                    // IL2CPP infrastructure calls always pass il2CppMethodInfo, ExecuteEvents,
                    // or an IsMethodInfo-flagged variable somewhere in the argument list.
                    var hasMethodInfoArg = false;
                    for (var i = 0; i < instruction.Operands.Count; i++)
                    {
                        if (i == 0) continue;
                        if (instruction.OpCode == OpCode.Call && i == 1) continue;
                        var arg = instruction.Operands[i];
                        if (arg is LocalVariable lv && (lv.IsMethodInfo
                            || lv.Name.ToLowerInvariant().Contains("methodinfo")
                            || lv.Name is "ExecuteEvents"))
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                        if (arg is FieldReference fr && (fr.Local.IsMethodInfo
                            || fr.Local.Name.ToLowerInvariant().Contains("methodinfo")))
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                        if (arg is MemoryOperand mo && mo.Base is LocalVariable moLocal && (moLocal.IsMethodInfo
                            || moLocal.Name.ToLowerInvariant().Contains("methodinfo")))
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                        if (arg is TypeAnalysisContext)
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                    }
                    if (hasMethodInfoArg)
                    {
                        _boilerplateInstructionIndices.Add(instruction.Index);
                        if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable trackDest)
                            _suppressedDispatchResults.Add(trackDest.Name);
                        return;
                    }

                    // Tertiary check: the pattern (variable, 0, variable) is very common for IL2CPP
                    // infrastructure calls where the second arg is a null method-info placeholder.
                    var secondArgIdx = firstArgIdx + 1;
                    if (instruction.Operands.Count > secondArgIdx)
                    {
                        var secondArg = instruction.Operands[secondArgIdx];
                        var secondArgIsZero = secondArg switch
                        {
                            int i when i == 0 => true,
                            uint ui when ui == 0 => true,
                            long l when l == 0 => true,
                            ulong ul when ul == 0 => true,
                            _ => false
                        };
                        if (secondArgIsZero)
                        {
                            _boilerplateInstructionIndices.Add(instruction.Index);
                            if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                                && instruction.Operands[1] is LocalVariable trackDest)
                                _suppressedDispatchResults.Add(trackDest.Name);
                            return;
                        }
                    }

                    // Check for a MemoryOperand first argument — vtable/interface dispatch through
                    // an unresolved field offset. These are IL2CPP infrastructure calls.
                    if (instruction.Operands.Count > firstArgIdx
                        && instruction.Operands[firstArgIdx] is MemoryOperand { Base: LocalVariable, Addend: > 0 }
                        && instruction.Operands.Count <= firstArgIdx + 2)
                    {
                        _boilerplateInstructionIndices.Add(instruction.Index);
                        if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable trackDest)
                            _suppressedDispatchResults.Add(trackDest.Name);
                        return;
                    }

                    // Secondary check: suppress indirect calls through a resolved function pointer,
                    // when that pointer came from a now-suppressed dispatch helper.
                    var suppressedBaseName = target switch
                    {
                        LocalVariable lv => _suppressedDispatchResults.Contains(lv.Name) ? lv.Name : null,
                        FieldReference fr => _suppressedDispatchResults.Contains(fr.Local.Name) ? fr.Local.Name : null,
                        MemoryOperand { Base: LocalVariable mb } => _suppressedDispatchResults.Contains(mb.Name) ? mb.Name : null,
                        _ => null
                    };
                    if (suppressedBaseName != null)
                    {
                        var isReturnValue = instruction.OpCode == OpCode.Call
                            && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable rvDest
                            && rvDest.Name == "returnValue";
                        if (!isReturnValue)
                        {
                            _boilerplateInstructionIndices.Add(instruction.Index);
                            // Track this result too so further uses can be suppressed.
                            if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                                && instruction.Operands[1] is LocalVariable trackDest)
                                _suppressedDispatchResults.Add(trackDest.Name);
                            return;
                        }
                    }

                    // Suppress known IL2CPP codegen dispatch/runtime-helper calls.
                    if (target is ulong infraAddr && IsInfrastructureAddress(infraAddr))
                    {
                        var isReturnValueAssign = instruction.OpCode == OpCode.Call
                            && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable infraDest
                            && infraDest.Name == "returnValue";
                        if (!isReturnValueAssign)
                        {
                            _boilerplateInstructionIndices.Add(instruction.Index);
                            if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                                && instruction.Operands[1] is LocalVariable trackDest)
                                _suppressedDispatchResults.Add(trackDest.Name);
                            return;
                        }
                    }

                    // Unresolved native call. When the address maps to a Unity API method, emit a
                    // clean C# call (no /* extern */). Property accessors (get_/set_/op_) are also
                    // rendered directly. Otherwise fall back to a traceable comment.
                    callExpr = target is ulong addr
                        ? ResolveUnityApiCall(addr, instruction) ?? FormatUnresolvedCall(_method, addr)
                        : "/* extern */";
                }
            }

            // Handle constructor marker: callExpr = "__CTOR__TypeName"
            if (callExpr != null && callExpr.StartsWith("__CTOR__"))
            {
                var ctorTypeName = callExpr.Substring(8);
                if (instruction.OpCode == OpCode.Call)
                {
                    var dest = FormatOperand(instruction.Operands[1]);
                    // Constructor args start at index 2 (no receiver, just real parameters)
                    var ctorArgs = new List<string>();
                    for (var i = 2; i < instruction.Operands.Count; i++)
                        ctorArgs.Add(FormatOperand(instruction.Operands[i]));
                    writer.Write(indent);
                    writer.WriteLine($"{dest} = new {ctorTypeName}({string.Join(", ", ctorArgs)});");
                }
                // For CallVoid: suppress — the Newobj instruction already emitted `new TypeName()`
                return;
            }

            // Handle property-getter marker: callExpr = "__PROPGET__receiver.propName"
            if (callExpr != null && callExpr.StartsWith("__PROPGET__"))
            {
                var propAccess = callExpr.Substring(11);
                if (instruction.OpCode == OpCode.Call)
                {
                    var dest = FormatOperand(instruction.Operands[1]);
                    writer.Write(indent);
                    writer.WriteLine($"{dest} = {propAccess};");
                }
                return;
            }

            // Handle property-setter marker: callExpr = "__PROPSET__receiver.propName = value"
            if (callExpr != null && callExpr.StartsWith("__PROPSET__"))
            {
                var assignment = callExpr.Substring(11);
                writer.Write(indent);
                writer.WriteLine($"{assignment};");
                return;
            }

            // Build the argument list, stripping the trailing IL2CPP method-info pointer (the
            // last operand is the native Il2CppMethodInfo* which has no C# equivalent). It is
            // emitted either as a dedicated IsMethodInfo local or, in stripped builds, as a
            // leftover zero constant.
            var argsStartIdx = instruction.OpCode == OpCode.Call ? 3 : 2;
            var argsList = GetCallArguments(instruction, argsStartIdx);

            var argsStr = string.Join(", ", argsList);

            if (instruction.OpCode == OpCode.Call)
            {
                var dest = FormatOperand(instruction.Operands[1]);
                writer.Write(indent);
                writer.WriteLine($"{dest} = {callExpr}({argsStr});");
            }
            else
            {
                writer.Write(indent);
                writer.WriteLine($"{callExpr}({argsStr});");
            }
        }

        /// <summary>
        /// Renders an unresolved native call target: when the address maps to known candidate
        /// methods we name the most likely one (best-effort, marked extern), otherwise a unique
        /// address-bearing placeholder. This keeps each unresolved call identifiable rather than
        /// collapsing every one into an identical <c>/* extern */</c>.
        /// </summary>
        private static string FormatUnresolvedCall(MethodAnalysisContext method, ulong address)
        {
            if (method.AppContext.MethodsByAddress.TryGetValue(address, out var candidates) && candidates.Count > 0)
            {
                var best = candidates[0];
                var typeName = best.DeclaringType?.Name ?? "?";
                return $"/* extern: {typeName}.{best.Name} */";
            }
            return $"/* extern_0x{address:X} */";
        }

        /// <summary>
        /// When an unresolved address maps to a known Unity type's method (not a property
        /// accessor or operator), this returns a clean C# call expression. Returns null so the
        /// caller falls back to /* extern */ for non-API calls, property accessors, operators,
        /// and methods with mangled names.
        /// </summary>
        private string? ResolveUnityApiCall(ulong address, Instruction instruction)
        {
            if (!_method.AppContext.MethodsByAddress.TryGetValue(address, out var candidates) || candidates.Count == 0)
                return null;

            var best = candidates[0];
            var typeName = best.DeclaringType?.Name;
            if (typeName == null || !s_knownUnityTypes.Contains(typeName))
                return null;

            var methodName = best.Name;
            var receiverIdx = instruction.OpCode == OpCode.Call ? 2 : 1;

            // Property getter: get_Foo → Type.Foo (static) or receiver.Foo (instance)
            if (methodName.StartsWith("get_"))
            {
                var propName = methodName.Substring(4);
                if (best.IsStatic)
                    return $"__PROPGET__{typeName}.{propName}";
                // Instance getter
                var getReceiver = instruction.Operands.Count > receiverIdx
                    ? FormatOperand(instruction.Operands[receiverIdx])
                    : "this";
                if (IsConstantReceiver(getReceiver))
                    getReceiver = "this";
                return $"__PROPGET__{getReceiver}.{propName}";
            }

            // Property setter: set_Foo → Type.Foo = value (static) or receiver.Foo = value (instance)
            if (methodName.StartsWith("set_"))
            {
                var propName = methodName.Substring(4);
                if (best.IsStatic)
                {
                    var value = instruction.Operands.Count > receiverIdx
                        ? FormatOperand(instruction.Operands[receiverIdx])
                        : "null";
                    return $"__PROPSET__{typeName}.{propName} = {value}";
                }
                // Instance setter
                var setReceiver = instruction.Operands.Count > receiverIdx
                    ? FormatOperand(instruction.Operands[receiverIdx])
                    : "this";
                if (IsConstantReceiver(setReceiver))
                    setReceiver = "this";
                var setValue = instruction.Operands.Count > receiverIdx + 1
                    ? FormatOperand(instruction.Operands[receiverIdx + 1])
                    : "null";
                return $"__PROPSET__{setReceiver}.{propName} = {setValue}";
            }

            // Constructor calls are redundant — the `new TypeName()` is already emitted by
            // the Newobj instruction that precedes the .ctor call. For CallVoid we suppress
            // the output entirely; for Call we emit `dest = new TypeName(args)`.
            if (methodName == ".ctor")
                return $"__CTOR__{typeName}";

            // Skip operators, events — the known-method path handles those when the target is
            // a MethodAnalysisContext; for unresolved addresses we keep /* extern */ for now.
            if (methodName.StartsWith("op_") || methodName.StartsWith("add_") || methodName.StartsWith("remove_")
                || methodName.StartsWith("."))
                return null;

            // Regular method call
            if (best.IsStatic)
                return $"{typeName}.{methodName}";
            if (instruction.Operands.Count > receiverIdx)
            {
                var receiver = FormatOperand(instruction.Operands[receiverIdx]);
                if (IsConstantReceiver(receiver))
                    return $"this.{methodName}";
                return $"{receiver}.{methodName}";
            }
            return $"this.{methodName}";
        }

        /// <summary>
        /// Collects the visible C# arguments of a call, skipping the trailing IL2CPP method-info
        /// pointer. The native method-info is appended as the final operand: either a dedicated
        /// <see cref="LocalVariable.IsMethodInfo"/> local, or - in stripped builds - a
        /// leftover zero constant. When the target method is known we also drop any trailing args
        /// beyond its signature (the method-info may have been mis-counted).
        /// </summary>
        private List<string> GetCallArguments(Instruction instruction, int argsStartIdx)
        {
            var args = new List<object>();
            for (var i = argsStartIdx; i < instruction.Operands.Count; i++)
                args.Add(instruction.Operands[i]);

            // Drop a trailing method-info local.
            if (args.Count > 0 && args[^1] is LocalVariable lastLocal && lastLocal.IsMethodInfo)
                args.RemoveAt(args.Count - 1);

            // If the target is known, trim to the declared parameter count (+1 for the receiver).
            if (instruction.Operands[0] is MethodAnalysisContext targetMethod)
            {
                var expected = targetMethod.Parameters.Count + (targetMethod.IsStatic ? 0 : 1);
                while (args.Count > expected)
                {
                    // Prefer trimming a trailing zero leftover method-info over real arguments.
                    if (args.Count > 0 && IsZero(args[^1]))
                        args.RemoveAt(args.Count - 1);
                    else
                        break;
                }
            }
            // No known target: drop a single trailing zero (common stripped method-info leftover).
            else if (args.Count > 0 && IsZero(args[^1]) && args.Count > 1)
            {
                args.RemoveAt(args.Count - 1);
            }

            return args.Select(FormatOperand).ToList();
        }

        private static readonly Dictionary<string, string> s_operatorMethods = new()
        {
            ["op_Equality"] = "==",
            ["op_Inequality"] = "!=",
            ["op_Addition"] = "+",
            ["op_Subtraction"] = "-",
            ["op_Multiply"] = "*",
            ["op_Division"] = "/",
            ["op_Modulus"] = "%",
            ["op_LessThan"] = "<",
            ["op_GreaterThan"] = ">",
            ["op_LessThanOrEqual"] = "<=",
            ["op_GreaterThanOrEqual"] = ">=",
            ["op_BitwiseAnd"] = "&",
            ["op_BitwiseOr"] = "|",
            ["op_ExclusiveOr"] = "^",
        };

        private static readonly Dictionary<string, string> s_unaryOperatorMethods = new()
        {
            ["op_LogicalNot"] = "!",
            ["op_OnesComplement"] = "~",
            ["op_UnaryNegation"] = "-",
            ["op_UnaryPlus"] = "+",
        };

        /// <summary>
        /// Returns true when <paramref name="address"/> is a native IL2CPP runtime helper (not a
        /// managed method). These are addresses in the binary's code section that do not appear
        /// in <see cref="ApplicationAnalysisContext.MethodsByAddress"/> — they are codegen
        /// dispatches, write barriers, metadata initializers, and other infrastructure that has
        /// no C# equivalent and should be suppressed in decompiled output.
        /// </summary>
        private bool IsInfrastructureAddress(ulong address)
        {
            _methodsByAddress ??= _method.AppContext.MethodsByAddress;
            return address != 0 && !_methodsByAddress.ContainsKey(address);
        }

        private void WriteReturn(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            // Inline `return returnValue;` when the return value was assigned in a predecessor block.
            if (instruction.Operands.Count > 0
                && instruction.Operands[0] is LocalVariable rv && rv == _returnLocal
                && _returnValueFlow != null && _instrToBlock != null)
            {
                string? finalVal = null;
                if (_instrToBlock.TryGetValue(instruction, out var retBlock)
                    && _returnValueFlow.TryGetValue(retBlock, out var flowVal))
                    finalVal = flowVal;
                if (finalVal == null)
                    finalVal = _singleReturnValue;
                if (finalVal != null)
                {
                    writer.Write(indent);
                    writer.WriteLine($"return {finalVal};");
                    return;
                }
            }

            if (instruction.Operands.Count > 0)
            {
                var value = FormatOperand(instruction.Operands[0]);
                writer.Write(indent);
                writer.WriteLine($"return {value};");
            }
            else
            {
                writer.Write(indent);
                writer.WriteLine("return;");
            }
        }

        private void WriteNewobj(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 2)
                return;

            var dest = FormatOperand(instruction.Operands[0]);
            var type = FormatTypeOperand(instruction.Operands[1]);

            var args = new List<string>();
            for (var i = 2; i < instruction.Operands.Count; i++)
                args.Add(FormatOperand(instruction.Operands[i]));

            writer.Write(indent);
            writer.WriteLine($"{dest} = new {type}({string.Join(", ", args)});");
        }

        private void WriteBinaryOp(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 3)
                return;

            var dest = FormatOperand(instruction.Operands[0]);
            var left = FormatOperand(instruction.Operands[1]);
            var right = FormatOperand(instruction.Operands[2]);

            // Suppress IL2CPP null-check flag computation: flag = [classLocal + 0x133] & 0x4
            if (instruction.OpCode == OpCode.And && instruction.Operands.Count >= 3
                && instruction.Operands[1] is MemoryOperand mem
                && mem.Base is LocalVariable baseLocal
                && baseLocal.Type is RuntimeClassTypeAnalysisContext
                && mem.Addend == 0x133)
                return;

            var op = instruction.OpCode switch
            {
                OpCode.Add => "+",
                OpCode.Subtract => "-",
                OpCode.Multiply => "*",
                OpCode.Divide => "/",
                OpCode.ShiftLeft => "<<",
                OpCode.ShiftRight => ">>",
                OpCode.And => "&",
                OpCode.Or => "|",
                OpCode.Xor => "^",
                _ => "?"
            };

            writer.Write(indent);
            writer.WriteLine($"{dest} = {left} {op} {right};");
        }

        private void WriteUnaryOp(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 2)
                return;

            var dest = FormatOperand(instruction.Operands[0]);
            var src = FormatOperand(instruction.Operands[1]);

            var op = instruction.OpCode switch
            {
                OpCode.Not => "~",
                OpCode.Negate => "-",
                _ => "?"
            };

            writer.Write(indent);
            writer.WriteLine($"{dest} = {op}{src};");
        }

        private void WriteComparison(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 3)
                return;

            var dest = FormatOperand(instruction.Operands[0]);
            var left = FormatOperand(instruction.Operands[1]);
            var right = FormatOperand(instruction.Operands[2]);

            // Suppress IL2CPP metadata comparisons (e.g., [type + 0xE0] != 0)
            if (instruction.Operands[1] is MemoryOperand metaMem
                && metaMem.Base is LocalVariable metaBase
                && metaBase.Type is RuntimeClassTypeAnalysisContext)
                return;

            // Boolean field/local pattern: boolExpr == 0 -> !boolExpr, boolExpr != 0 -> boolExpr
            if (instruction.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual)
            {
                object? boolOp = null;
                object? zeroOp = null;
                if (IsBooleanOperand(instruction.Operands[1]) && IsBooleanZero(instruction.Operands[2]))
                {
                    boolOp = instruction.Operands[1];
                    zeroOp = instruction.Operands[2];
                }
                else if (IsBooleanOperand(instruction.Operands[2]) && IsBooleanZero(instruction.Operands[1]))
                {
                    boolOp = instruction.Operands[2];
                    zeroOp = instruction.Operands[1];
                }

                if (boolOp != null)
                {
                    var boolVal = GetBooleanZeroValue(zeroOp!);
                    var fieldExpr = FormatOperand(boolOp);

                    if (instruction.OpCode == OpCode.CheckEqual)
                    {
                        writer.Write(indent);
                        writer.WriteLine($"{dest} = {(boolVal ? fieldExpr : $"!{fieldExpr}")};");
                    }
                    else
                    {
                        writer.Write(indent);
                        writer.WriteLine($"{dest} = {(boolVal ? $"!{fieldExpr}" : fieldExpr)};");
                    }
                    return;
                }
            }

            // Identity comparisons: x == x, x >= x, x <= x are always true; x != x, x > x, x < x
            // are always false. IL2CPP lowers boolean/unity null-checks into things like
            // `flag = (zeroReg == zeroReg)` which should collapse to a constant.
            if (ReferenceEquals(instruction.Operands[1], instruction.Operands[2])
                || (instruction.Operands[1] is LocalVariable idA && instruction.Operands[2] is LocalVariable idB && idA.Name == idB.Name))
            {
                var identityIsTrue = instruction.OpCode is OpCode.CheckEqual or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual;
                writer.Write(indent);
                writer.WriteLine($"{dest} = {(identityIsTrue ? "true" : "false")};");
                return;
            }

            // Constant folding: comparing two integer literals collapses to a boolean constant.
            if (IsIntConstant(instruction.Operands[1]) && IsIntConstant(instruction.Operands[2]))
            {
                var folded = CompareConstants(instruction.OpCode, instruction.Operands[1], instruction.Operands[2]);
                writer.Write(indent);
                writer.WriteLine($"{dest} = {(folded ? "true" : "false")};");
                return;
            }

            // Null check for reference types
            if (IsZeroComparison(instruction.Operands[2]) && IsLikelyReferenceType(instruction.Operands[1]))
                right = "null";
            else if (IsZeroComparison(instruction.Operands[1]) && IsLikelyReferenceType(instruction.Operands[2]))
                left = "null";

            var op = instruction.OpCode switch
            {
                OpCode.CheckEqual => "==",
                OpCode.CheckNotEqual => "!=",
                OpCode.CheckGreater => ">",
                OpCode.CheckGreaterOrEqual => ">=",
                OpCode.CheckLess => "<",
                OpCode.CheckLessOrEqual => "<=",
                _ => "?"
            };

            writer.Write(indent);
            writer.WriteLine($"{dest} = {left} {op} {right};");
        }

        private static bool IsZeroComparison(object operand)
        {
            return operand switch
            {
                ulong ul => ul == 0,
                uint ui => ui == 0,
                int i => i == 0,
                long l => l == 0,
                float f => f == 0f,
                double d => d == 0.0,
                _ => false
            };
        }

        private static bool IsIntConstant(object operand)
            => operand is int or uint or long or ulong;

        private static readonly HashSet<string> s_comparisonOps = new() { "==", "!=", ">", "<", ">=", "<=" };

        private static bool la_ReferencesEqual(object a, object b)
            => ReferenceEquals(a, b) || (a is LocalVariable la && b is LocalVariable lb && la.Name == lb.Name);

        private static OpCode OperatorToOpCode(string op) => op switch
        {
            "==" => OpCode.CheckEqual,
            "!=" => OpCode.CheckNotEqual,
            ">" => OpCode.CheckGreater,
            "<" => OpCode.CheckLess,
            ">=" => OpCode.CheckGreaterOrEqual,
            "<=" => OpCode.CheckLessOrEqual,
            _ => OpCode.CheckEqual
        };


        private static bool CompareConstants(OpCode op, object a, object b)
        {
            if (a is ulong or uint || b is ulong or uint)
            {
                var ux = Convert.ToUInt64(a);
                var uy = Convert.ToUInt64(b);
                return op switch
                {
                    OpCode.CheckEqual => ux == uy,
                    OpCode.CheckNotEqual => ux != uy,
                    OpCode.CheckGreater => ux > uy,
                    OpCode.CheckLess => ux < uy,
                    OpCode.CheckGreaterOrEqual => ux >= uy,
                    OpCode.CheckLessOrEqual => ux <= uy,
                    _ => false
                };
            }

            try
            {
                var x = Convert.ToInt64(a);
                var y = Convert.ToInt64(b);
                return op switch
                {
                    OpCode.CheckEqual => x == y,
                    OpCode.CheckNotEqual => x != y,
                    OpCode.CheckGreater => x > y,
                    OpCode.CheckLess => x < y,
                    OpCode.CheckGreaterOrEqual => x >= y,
                    OpCode.CheckLessOrEqual => x <= y,
                    _ => false
                };
            }
            catch
            {
                var ux = Convert.ToUInt64(a);
                var uy = Convert.ToUInt64(b);
                return op switch
                {
                    OpCode.CheckEqual => ux == uy,
                    OpCode.CheckNotEqual => ux != uy,
                    OpCode.CheckGreater => ux > uy,
                    OpCode.CheckLess => ux < uy,
                    OpCode.CheckGreaterOrEqual => ux >= uy,
                    OpCode.CheckLessOrEqual => ux <= uy,
                    _ => false
                };
            }
        }


        /// <summary>
        /// True when a formatted call-receiver is a numeric/constant literal, which can never be a
        /// valid C# object receiver. IL2CPP emits the native 'this' pointer or a method-info as a
        /// constant in stripped builds; in that case the receiver should be 'this'.
        /// </summary>
        private static bool IsConstantReceiver(string receiver)
        {
            if (receiver is "0" or "1" or "null")
                return true;
            if (receiver.StartsWith("0x"))
                return true;
            // Any pure integer literal (e.g. "42") is not a valid receiver.
            return int.TryParse(receiver, out _);
        }

        private static bool IsLikelyReferenceType(object operand)
        {
            return operand switch
            {
                LocalVariable local => local.IsThis || (local.Type != null && !IsValueType(local.Type)),
                FieldReference field => field.Field?.FieldType != null && !IsValueType(field.Field.FieldType),
                MethodAnalysisContext => false,
                _ => false
            };
        }

        private static bool IsBooleanType(object operand)
        {
            return operand switch
            {
                LocalVariable local => local.Type != null && local.Type.Name == "Boolean",
                FieldReference field => field.Field?.FieldType != null && field.Field.FieldType.Name == "Boolean",
                _ => false
            };
        }

        /// <summary>
        /// Like <see cref="IsBooleanType"/> but also recognises offset-based field accesses
        /// (MemoryOperand) on `this`/a typed local whose resolved field is a System.Boolean. This
        /// lets us collapse `boolField != 0` → `boolField` and `boolField == 0` → `!boolField`
        /// even when the access was not resolved to a FieldReference.
        /// </summary>
        private bool IsBooleanOperand(object operand)
        {
            if (IsBooleanType(operand))
                return true;
            if (operand is LocalVariable lv && _booleanLocals != null && _booleanLocals.Contains(lv))
                return true;
            if (operand is MemoryOperand mem && mem.Base is LocalVariable baseLocal)
            {
                var type = baseLocal.Type ?? (baseLocal.IsThis ? _method.DeclaringType : null);
                if (type != null)
                {
                    var field = FindFieldByOffset(type, mem.Addend);
                    if (field?.FieldType?.Name == "Boolean")
                        return true;
                }
            }
            return false;
        }

        private static bool IsBooleanZero(object operand)
        {
            return operand switch
            {
                ulong ul => ul == 0 || ul == 1,
                uint ui => ui == 0 || ui == 1,
                int i => i == 0 || i == 1,
                long l => l == 0 || l == 1,
                _ => false
            };
        }

        private static bool GetBooleanZeroValue(object operand)
        {
            return operand switch
            {
                ulong ul => ul != 0,
                uint ui => ui != 0,
                int i => i != 0,
                long l => l != 0,
                _ => false
            };
        }

        private static bool IsValueType(TypeAnalysisContext type)
        {
            var name = type.Name;
            return name is "Int32" or "UInt32" or "Int64" or "UInt64"
                or "Int16" or "UInt16" or "SByte" or "Byte"
                or "Single" or "Double" or "Boolean" or "Char"
                or "IntPtr" or "UIntPtr" or "Decimal";
        }

        /// <summary>
        /// Finds the field at the given IL2CPP layout offset, walking up the base-type hierarchy so
        /// that field accesses into inherited members resolve (their offset is relative to the full
        /// object, not just the most-derived type).
        /// </summary>
        private static FieldAnalysisContext? FindFieldByOffset(TypeAnalysisContext? type, long offset)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                var field = current.Fields.FirstOrDefault(f => f.BackingData?.FieldOffset == offset);
                if (field != null)
                    return field;

                // Stop at System.Object / ValueType to avoid walking into framework roots.
                if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                    break;
            }
            return null;
        }

        /// <summary>
        /// Finds the field whose layout range contains <paramref name="offset"/> (for when the offset
        /// is not an exact field start but lands inside a struct/vector field, e.g. <c>this + 0x28</c>
        /// falling at <c>this.worldPos.z</c> when <c>worldPos</c> is a Vector3 at 0x20). Returns the
        /// enclosing field and the sub-offset from its start.
        /// </summary>
        private static (FieldAnalysisContext field, long subOffset)? FindEnclosingField(TypeAnalysisContext? type, long offset)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                var fields = current.Fields
                    .Where(f => f.BackingData?.FieldOffset is { } fo && fo <= offset)
                    .OrderByDescending(f => f.BackingData!.FieldOffset)
                    .ToList();
                if (fields.Count == 0)
                {
                    if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                        break;
                    continue;
                }

                // The field with the greatest offset <= target is the only plausible container.
                var f = fields[0];
                var fo = f.BackingData!.FieldOffset;
                long extent;
                var sibling = current.Fields
                    .Where(s => s.BackingData?.FieldOffset is { } so && so > fo)
                    .OrderBy(s => s.BackingData!.FieldOffset)
                    .FirstOrDefault();
                if (sibling != null)
                    extent = sibling.BackingData!.FieldOffset - fo;
                else
                    extent = GetVectorComponentCount(f.FieldType) * 4; // last field: only trust vector types
                if (offset < fo + extent)
                    return (f, offset - fo);

                if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                    break;
            }
            return null;
        }

        private static int GetVectorComponentCount(TypeAnalysisContext? type)
        {
            if (type == null) return 0;
            return type.Name switch
            {
                "Vector2" => 2,
                "Vector3" => 3,
                "Vector4" or "Quaternion" or "Color" or "Color32" => 4,
                _ => 0
            };
        }

        private static string? GetVectorComponentName(TypeAnalysisContext? type, long subOffset)
        {
            if (type == null || subOffset < 0 || subOffset % 4 != 0) return null;
            var idx = (int)(subOffset / 4);
            var names = type.Name switch
            {
                "Vector2" => new[] { "x", "y" },
                "Vector3" => new[] { "x", "y", "z" },
                "Vector4" or "Quaternion" => new[] { "x", "y", "z", "w" },
                "Color" or "Color32" => new[] { "r", "g", "b", "a" },
                _ => null
            };
            if (names == null || idx >= names.Length) return null;
            return names[idx];
        }

        /// <summary>
        /// True when the operand reads the compiler-generated <>4__this field (the captured
        /// enclosing instance) off a display class, whether resolved as a FieldReference or as an
        /// offset-based MemoryOperand.
        /// </summary>
        private bool IsCapturedOuterThisRead(object operand)
        {
            switch (operand)
            {
                case FieldReference { Field.Name: "<>4__this" }:
                    return true;
                case MemoryOperand { Base: LocalVariable memBase } mem when mem.Addend > 0:
                    // The base local's type may be unset when it is 'this'; fall back to the
                    // declaring (display class) type in that case.
                    var baseType = memBase.Type ?? (memBase.IsThis ? _method.DeclaringType : null);
                    if (baseType == null)
                        return false;
                    var field = FindFieldByOffset(baseType, (long)mem.Addend);
                    return field?.Name == "<>4__this";
                default:
                    return false;
            }
        }

        private string FormatOperand(object operand)
        {
            return operand switch
            {
                LocalVariable local => ResolveLocalName(local),
                FieldReference field => FormatFieldReference(field),
                string s => $"\"{EscapeString(s)}\"",
                int i => i.ToString(),
                uint ui => ui.ToString(),
                long l => l.ToString(),
                ulong ul => FormatULongOperand(ul),
                float f => FormatFloat(f),
                double d => $"{d}",
                bool b => b ? "true" : "false",
                TypeAnalysisContext type => CsFileUtils.GetTypeName(type),
                MethodAnalysisContext method => $"{method.DeclaringType?.Name}.{method.Name}",
                MemoryOperand mem => FormatMemoryOperand(mem),
                Instruction instr => $"@{instr.Index}",
                Block block => $"Block_{block.ID}",
                _ => $"/* {operand} */"
            };
        }

        /// <summary>
        /// Scans all ISIL instructions for locals and assigns human-readable names derived from
        /// their type. For example a local of type Foxo becomes "foxo"; if there are two such
        /// locals they become "foxo" and "foxo2".
        /// </summary>
        private void BuildFriendlyLocalNames(ISILControlFlowGraph cfg)
        {
            // Collect every local that appears in any operand, keyed by type FullName.
            var typeCounts = new Dictionary<string, int>();
            var typeNames = new Dictionary<string, string>(); // FullName → friendly base name
            var localTypes = new Dictionary<string, string>(); // local name → type FullName

            // Collect parameter names so we never rename them
            var paramNames = new HashSet<string>(
                _method.ParameterLocals.Select(p => p.Name)
            );

            void RegisterLocal(LocalVariable lv)
            {
                if (lv == null || lv.IsThis || lv.IsReturn || lv.Name == "Il2CppMethodInfo")
                    return;
                if (lv.Type == null)
                    return;
                // Never rename method parameters away from their metadata name
                if (paramNames.Contains(lv.Name))
                    return;
                var key = lv.Type.FullName;
                if (localTypes.ContainsKey(lv.Name))
                    return; // already registered
                localTypes[lv.Name] = key;

                if (!typeNames.ContainsKey(key))
                    typeNames[key] = DeriveBaseName(lv.Type);
                typeCounts.TryGetValue(key, out var cnt);
                typeCounts[key] = cnt + 1;
            }

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    foreach (var op in instr.Operands)
                    {
                        switch (op)
                        {
                            case LocalVariable lv:
                                RegisterLocal(lv);
                                break;
                            case FieldReference fr:
                                RegisterLocal(fr.Local);
                                break;
                            case MemoryOperand { Base: LocalVariable mb }:
                                RegisterLocal(mb);
                                break;
                        }
                    }
                    if (instr.Destination is LocalVariable dest)
                        RegisterLocal(dest);
                    if (instr.Destination is MemoryOperand { Base: LocalVariable destBase })
                        RegisterLocal(destBase);
                }
            }

            // Second pass: assign friendly names respecting occurrence counts.
            var occurrenceCounts = new Dictionary<string, int>(); // FullName → how many assigned so far
            foreach (var kvp in localTypes)
            {
                var fullName = kvp.Value;
                var baseName = typeNames[fullName];
                occurrenceCounts.TryGetValue(fullName, out var idx);
                occurrenceCounts[fullName] = idx + 1;

                var friendly = idx == 0 ? baseName : $"{baseName}{idx + 1}";
                _friendlyLocalNames[kvp.Key] = friendly;
            }
        }

        /// <summary>
        /// Derives a camelCase base name from a type, e.g. Foxo → "foxo", Animator → "animator".
        /// </summary>
        private static string DeriveBaseName(TypeAnalysisContext type)
        {
            var name = type.Name;

            // Primitive type mappings
            return name switch
            {
                "Boolean" => "flag",
                "Int32" or "UInt32" or "Int64" or "UInt64" or "Int16" or "UInt16"
                    or "Single" or "Double" or "Decimal" or "SByte" or "Byte" => "num",
                "Char" => "ch",
                "String" => "text",
                "IntPtr" or "UIntPtr" => "ptr",
                _ => CamelCase(name)
            };
        }

        private static string CamelCase(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "val";
            // Handle array types: "String[]" → camelCase("String") + "Array"
            var isArray = name.EndsWith("[]");
            if (isArray)
                name = name.Substring(0, name.Length - 2);
            // Strip generic suffix like `1
            var idx = name.IndexOf('`');
            if (idx >= 0)
                name = name.Substring(0, idx);
            var result = char.ToLowerInvariant(name[0]) + (name.Length > 1 ? name.Substring(1) : "");
            if (isArray)
                result += "Array";
            return result;
        }

        private string FormatLocalName(LocalVariable local)
        {
            if (local.IsThis) return "this";
            if (local.IsReturn) return "returnValue";
            if (local.IsMethodInfo && local.Type is RuntimeMethodInfoAnalysisContext methodInfo)
                return $"methodof({methodInfo.RepresentedMethod.DeclaringType?.Name}.{methodInfo.RepresentedMethod.Name})";
            if (local.Type is RuntimeClassTypeAnalysisContext classType)
                return $"typeof({CsFileUtils.GetTypeName(classType.RepresentedType)})";
            if (local.Name == "Il2CppMethodInfo")
                return "Il2CppType";
            return local.Name;
        }

        private string ResolveLocalName(LocalVariable local)
        {
            var name = FormatLocalName(local);
            // FormatLocalName returns "this" for IsThis etc. — in those cases just return it.
            if (name is "this" or "returnValue" or "Il2CppType" || name.StartsWith("methodof(") || name.StartsWith("typeof("))
                return name;

            // Apply copy propagation aliases to get the root variable
            if (_copyAliases.TryGetValue(name, out var alias))
                name = alias;
            // Check if this local is a copy of 'this'
            if (_thisAliases.Contains(name) || _outerThisAliases.Contains(name))
                return "this";
            // Heuristic: if local's type matches the declaring type and we're in a non-static method, it's 'this'
            if (!_method.IsStatic && _method.DeclaringType != null && local.Type != null
                && local.Type.FullName == _method.DeclaringType.FullName)
                return "this";
            return ApplyFriendlyName(name);
        }

        private string ApplyFriendlyName(string rawName)
        {
            return _friendlyLocalNames.TryGetValue(rawName, out var friendly) ? friendly : rawName;
        }

        private string FormatFieldReference(FieldReference field)
        {
            // Reading the captured outer instance (<>4__this) off a display class yields the
            // enclosing 'this'. Collapse `<display>.<>4__this` to just `this`.
            if (field.Field.Name == "<>4__this")
                return "this";

            var localName = ResolveLocalName(field.Local);
            var fieldName = IsGeneratedClosureType(field.Field.DeclaringType) ? CleanClosureFieldName(field.Field.Name, field.Field.DeclaringType) : field.Field.Name;
            return $"{localName}.{fieldName}";
        }

        private static string FormatULongOperand(ulong ul)
        {
            return ul switch
            {
                0 => "0",
                1 => "1",
                0xFFFFFFFF => "-1",
                0xFFFFFF => "-1",
                _ => $"0x{ul:X}"
            };
        }

        private static string FormatFloat(float f)
        {
            if (float.IsNaN(f)) return "float.NaN";
            if (float.IsInfinity(f)) return f > 0 ? "float.PositiveInfinity" : "float.NegativeInfinity";
            return f.ToString("G", System.Globalization.CultureInfo.InvariantCulture) + "f";
        }

        private static bool IsPrimitiveTypeName(string name)
        {
            return name is "Boolean" or "Byte" or "SByte" or "Int16" or "UInt16"
                or "Int32" or "UInt32" or "Int64" or "UInt64" or "Single"
                or "Double" or "Char" or "String";
        }

        /// <summary>
        /// Formats the right-hand side value assigned to the return local by an instruction, or null
        /// if the instruction cannot be represented as a plain value (e.g. unsupported opcode).
        /// </summary>
        private string? FormatReturnRhs(Instruction instr)
        {
            switch (instr.OpCode)
            {
                case OpCode.Move when instr.Operands.Count >= 2:
                    return FormatOperand(instr.Operands[1]);

                case OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide
                    or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.And or OpCode.Or or OpCode.Xor
                    when instr.Operands.Count >= 3:
                    var bop = instr.OpCode switch
                    {
                        OpCode.Add => "+",
                        OpCode.Subtract => "-",
                        OpCode.Multiply => "*",
                        OpCode.Divide => "/",
                        OpCode.ShiftLeft => "<<",
                        OpCode.ShiftRight => ">>",
                        OpCode.And => "&",
                        OpCode.Or => "|",
                        OpCode.Xor => "^",
                        _ => "?"
                    };
                    return $"{FormatOperand(instr.Operands[1])} {bop} {FormatOperand(instr.Operands[2])}";

                case OpCode.Not or OpCode.Negate when instr.Operands.Count >= 2:
                    var uop = instr.OpCode == OpCode.Not ? "~" : "-";
                    return $"{uop}{FormatOperand(instr.Operands[1])}";

                // Call/Newobj definitions are left as-is (returning a reconstructed call here would
                // duplicate WriteCall's logic and risk divergence); the same-block inline already
                // handles the common `returnValue = Call(); return returnValue;` case.
                case OpCode.Call or OpCode.Newobj:
                    return null;

                default:
                    return null;
            }
        }

        private string FormatTypeOperand(object operand)
        {
            return operand switch
            {
                RuntimeClassTypeAnalysisContext classType => CsFileUtils.GetTypeName(classType.RepresentedType),
                TypeAnalysisContext type => CsFileUtils.GetTypeName(type),
                LocalVariable local => local.Type != null ? CsFileUtils.GetTypeName(local.Type) : "object",
                _ => "object"
            };
        }

        private string FormatMemoryOperand(MemoryOperand mem)
        {
            // Absolute-address constant (no base/offset arithmetic) — these are IL2CPP literal-pool
            // entries (e.g. `360f`). Read the bytes from the binary and emit a real numeric literal.
            if (mem.IsConstant)
            {
                var literal = TryResolveConstLiteral(mem.Addend);
                if (literal != null)
                    return literal;
            }

            // Try to resolve to a field if base is a known type (walking the base-type hierarchy,
            // since IL2CPP field offsets are relative to the full object layout including bases).
            if (mem.Base is LocalVariable local && local.Type != null && mem.Addend > 0 && mem.Index == null)
            {
                var field = FindFieldByOffset(local.Type, (long)mem.Addend);
                if (field != null)
                {
                    // Reading <>4__this off a display class is the captured enclosing 'this'.
                    if (field.Name == "<>4__this")
                        return "this";
                    var baseName = ResolveLocalName(local);
                    if (baseName != "this" && !_method.IsStatic && _method.DeclaringType != null
                        && _method.DeclaringType.Fields.Any(f => f.Name == field.Name))
                        baseName = "this";
                    return $"{baseName}.{CleanClosureFieldName(field.Name, field.DeclaringType)}";
                }

                // Offset lands inside a struct/vector field (e.g. this.worldPos.z).
                var enclosing = FindEnclosingField(local.Type, (long)mem.Addend);
                if (enclosing != null)
                {
                    var comp = GetVectorComponentName(enclosing.Value.field.FieldType, enclosing.Value.subOffset);
                    if (comp != null)
                    {
                        var baseName = ResolveLocalName(local);
                        if (baseName != "this" && !_method.IsStatic && _method.DeclaringType != null
                            && _method.DeclaringType.Fields.Any(f => f.Name == enclosing.Value.field.Name))
                            baseName = "this";
                        return $"{baseName}.{CleanClosureFieldName(enclosing.Value.field.Name, enclosing.Value.field.DeclaringType)}.{comp}";
                    }
                }
            }

            // Heuristic: field access where base is a local with no type, but the field offset
            // matches a field on the declaring type → it's 'this'
            if (!_method.IsStatic && _method.DeclaringType != null && mem.Base is LocalVariable thisCandidate && thisCandidate.Type == null && mem.Addend > 0 && mem.Index == null)
            {
                var field = FindFieldByOffset(_method.DeclaringType, (long)mem.Addend);
                if (field != null)
                {
                    var baseName = "this";
                    return $"{baseName}.{CleanClosureFieldName(field.Name, field.DeclaringType)}";
                }

                var enclosing = FindEnclosingField(_method.DeclaringType, (long)mem.Addend);
                if (enclosing != null)
                {
                    var comp = GetVectorComponentName(enclosing.Value.field.FieldType, enclosing.Value.subOffset);
                    if (comp != null)
                        return $"this.{CleanClosureFieldName(enclosing.Value.field.Name, enclosing.Value.field.DeclaringType)}.{comp}";
                }
            }

            // Array/list element access pattern: [base + dataOffset + index * elementSize]
            if (mem.Index != null && mem.Scale > 0 && mem.Base is LocalVariable arrLocal && arrLocal.Type != null)
            {
                var indexExpr = FormatOperand(mem.Index);
                var baseName = ResolveLocalName(arrLocal);
                return $"{baseName}[{indexExpr}]";
            }

            var parts = new List<string>();
            if (mem.Base != null)
                parts.Add(FormatOperand(mem.Base));
            if (mem.Addend != 0)
                parts.Add($"0x{mem.Addend:X}");
            if (mem.Index != null)
            {
                var indexPart = FormatOperand(mem.Index);
                if (mem.Scale > 1)
                    indexPart += $" * {mem.Scale}";
                parts.Add(indexPart);
            }
            return parts.Count > 0 ? $"/* [{string.Join(" + ", parts)}] */" : "/* [?] */";
        }

        /// <summary>
        /// Resolves an absolute-address constant (IL2CPP literal-pool entry, e.g. `360f`) by reading
        /// the bytes at that virtual address from the binary. Returns a C# numeric literal, or null if
        /// the address can't be read or the value doesn't look like a hand-authored constant (e.g. it
        /// is a re-interpreted pointer). Reads 4 bytes first (the common float case) and falls back
        /// to 8 bytes (double) only when the float interpretation is implausible.
        /// </summary>
        private string? TryResolveConstLiteral(long addend)
        {
            try
            {
                var binary = _method.AppContext.Binary;
                if (binary == null || !binary.TryMapVirtualAddressToRaw((ulong)addend, out var raw))
                    return null;

                var bytes = binary.Reader.ReadByteArrayAtRawAddress(raw, 8);
                if (bytes == null || bytes.Length < 4)
                    return null;

                var f = BitConverter.ToSingle(bytes, 0);
                var fLooksLikeLiteral = !float.IsNaN(f) && !float.IsInfinity(f)
                    && Math.Abs(f) < 1e30
                    && !(Math.Abs(f) >= 1e7 && f == Math.Truncate(f)); // large integers are likely pointers
                if (fLooksLikeLiteral)
                {
                    var fs = f.ToString("R", CultureInfo.InvariantCulture);
                    if (fs.Length <= 17)
                        return $"{fs}f";
                }

                if (bytes.Length >= 8)
                {
                    var d = BitConverter.ToDouble(bytes, 0);
                    var dLooksLikeLiteral = !double.IsNaN(d) && !double.IsInfinity(d)
                        && Math.Abs(d) < 1e300
                        && !(Math.Abs(d) >= 1e15 && d == Math.Truncate(d));
                    if (dLooksLikeLiteral)
                    {
                        var ds = d.ToString("R", CultureInfo.InvariantCulture);
                        if (ds.Length <= 17)
                            return $"{ds}d";
                    }
                }
            }
            catch
            {
                // If anything fails, leave the operand unresolved.
            }
            return null;
        }

        private static string GetIndent(int level) => new('\t', level);
    }
}
