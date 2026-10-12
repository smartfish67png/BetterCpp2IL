#nullable disable
using System;
using System.Collections.Generic;
using System.Text;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;

namespace Cpp2IL.Core.Mono;

/// <summary>
/// Helpers for turning AsmResolver type references / signatures into readable C# type names.
/// This is best-effort and used for the structural C# dump produced by the Mono backend.
/// </summary>
public static class MonoTypePrinter
{
    private static readonly Dictionary<string, string> PrimitiveMap = new()
    {
        ["System.Boolean"] = "bool",
        ["System.Char"] = "char",
        ["System.SByte"] = "sbyte",
        ["System.Byte"] = "byte",
        ["System.Int16"] = "short",
        ["System.UInt16"] = "ushort",
        ["System.Int32"] = "int",
        ["System.UInt32"] = "uint",
        ["System.Int64"] = "long",
        ["System.UInt64"] = "ulong",
        ["System.Single"] = "float",
        ["System.Double"] = "double",
        ["System.IntPtr"] = "nint",
        ["System.UIntPtr"] = "nuint",
        ["System.String"] = "string",
        ["System.Object"] = "object",
        ["System.Void"] = "void",
        ["System.TypedReference"] = "typedref",
    };

    public static string ToCSharpType(this TypeSignature signature)
    {
        var sb = new StringBuilder();
        AppendType(signature, sb, true);
        return sb.ToString();
    }

    public static string ToCSharpType(this ITypeDefOrRef typeDefOrRef)
    {
        var sb = new StringBuilder();
        AppendTypeDefOrRef(typeDefOrRef, sb, true);
        return sb.ToString();
    }

    private static void AppendType(TypeSignature signature, StringBuilder sb, bool topLevel)
    {
        switch (signature)
        {
            case CorLibTypeSignature corLib:
                sb.Append(PrimitiveMap.TryGetValue(corLib.FullName, out var prim) ? prim : corLib.FullName);
                return;

            case GenericParameterSignature genericParam:
                sb.Append(genericParam.ParameterType == GenericParameterType.Method ? $"!!{genericParam.Index}" : $"!{genericParam.Index}");
                return;

            case ArrayTypeSignature array:
                AppendType(array.BaseType, sb, false);
                sb.Append('[').Append(',', Math.Max(0, array.Dimensions.Count - 1)).Append(']');
                return;

            case SzArrayTypeSignature szArray:
                AppendType(szArray.BaseType, sb, false);
                sb.Append("[]");
                return;

            case ByReferenceTypeSignature byRef:
                sb.Append("ref ");
                AppendType(byRef.BaseType, sb, false);
                return;

            case PointerTypeSignature pointer:
                AppendType(pointer.BaseType, sb, false);
                sb.Append('*');
                return;

            case GenericInstanceTypeSignature generic:
                AppendTypeDefOrRef(generic.GenericType, sb, false);
                sb.Append('<');
                for (var i = 0; i < generic.TypeArguments.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    AppendType(generic.TypeArguments[i], sb, false);
                }
                sb.Append('>');
                return;

            default:
                if (signature is TypeDefOrRefSignature tdr)
                    AppendTypeDefOrRef(tdr.Type, sb, topLevel);
                else
                    sb.Append(signature.FullName);
                return;
        }
    }

    private static void AppendTypeDefOrRef(ITypeDefOrRef type, StringBuilder sb, bool topLevel)
    {
        var ns = (string)type.Namespace;
        var nm = (string)type.Name;
        var name = string.IsNullOrEmpty(ns) ? nm : $"{ns}.{nm}";

        //Strip the backtick used for generic type definitions (e.g. List`1 -> List)
        var backtick = name.IndexOf('`');
        if (backtick >= 0)
            name = name.Substring(0, backtick);

        sb.Append(name);
    }
}
