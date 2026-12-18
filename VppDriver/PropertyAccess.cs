using Cognex.VisionPro;
using Cognex.VisionPro.Implementation.Internal;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
namespace VppDriver
{
    // Property paths, value parsing, VisionPro type resolution and the vpp_get/set_property handler.
    partial class Program
    {
        private static readonly Dictionary<Type, PropertyInfo[]> typePropertiesCache = new Dictionary<Type, PropertyInfo[]>();

        // KB-verified ShortName -> FullName table (拒绝拼名失败)
        private static readonly Dictionary<string, string> KnownTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Container tools (no "Tool" suffix - 启发式必然拼错)
            { "CogToolBlock",            "Cognex.VisionPro.ToolBlock.CogToolBlock" },
            { "CogToolGroup",            "Cognex.VisionPro.ToolGroup.CogToolGroup" },
            { "CogJob",                  "Cognex.VisionPro.QuickBuild.CogJob" },
            { "CogJobManager",           "Cognex.VisionPro.QuickBuild.CogJobManager" },

            // Standard processing tools (启发式可能拼对)
            { "CogBlobTool",             "Cognex.VisionPro.Blob.CogBlobTool" },
            { "CogPMAlignTool",          "Cognex.VisionPro.PMAlign.CogPMAlignTool" },
            { "CogCaliperTool",          "Cognex.VisionPro.Caliper.CogCaliperTool" },
            { "CogImageFileTool",        "Cognex.VisionPro.ImageFile.CogImageFileTool" },
            { "CogResultsAnalysisTool",  "Cognex.VisionPro.ResultsAnalysis.CogResultsAnalysisTool" },

            // 启发式会拼错的（namespace ≠ short name 推断）
            { "CogIPOneImageTool",       "Cognex.VisionPro.ImageProcessing.CogIPOneImageTool" },
            { "CogHistogramTool",        "Cognex.VisionPro.ImageProcessing.CogHistogramTool" },
            { "CogPolarUnwrapTool",      "Cognex.VisionPro.ImageProcessing.CogPolarUnwrapTool" },
            { "CogFixtureTool",          "Cognex.VisionPro.CalibFix.CogFixtureTool" },
            { "CogCalibCheckerboardTool","Cognex.VisionPro.CalibFix.CogCalibCheckerboardTool" },
            { "CogDataAnalysisTool",     "Cognex.VisionPro.CogDataAnalysisTool" },
            { "CogInputImageTool",       "Cognex.VisionPro.QuickBuild.Implementation.Internal.CogInputImageTool" },
        };

        // 模糊匹配候选（fallback 提示，让 AI 不用 kb_search）
        private static string TypeCandidatesHint(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName)) return "";
            try
            {
                var matches = new List<string>();
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic) continue;
                    if (!asm.FullName.StartsWith("Cognex", StringComparison.OrdinalIgnoreCase)) continue;
                    Type[] types;
                    try { types = asm.GetTypes(); } catch { continue; }
                    foreach (var t in types)
                    {
                        if (!t.IsClass || t.IsAbstract) continue;
                        if (t.Name.Equals(shortName, StringComparison.OrdinalIgnoreCase) ||
                            t.Name.IndexOf(shortName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            shortName.IndexOf(t.Name, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            matches.Add(t.FullName);
                        }
                    }
                }
                if (matches.Count == 0) return "";
                var top = matches.Distinct().Take(5);
                return $" Candidates: [{string.Join(", ", top)}]";
            }
            catch { return ""; }
        }

        // =========================================================================
        // --- 核心工具：解析、Get/Set、类型转换 ---
        // =========================================================================

        static object SmartParseValue(Type targetType, string valStr)
        {
            if (valStr == null) return null;

            if (targetType.IsEnum)
            {
                try { return Enum.Parse(targetType, valStr, true); } catch { }
                if (valStr.Contains("."))
                {
                    string simpleName = valStr.Substring(valStr.LastIndexOf('.') + 1);
                    try { return Enum.Parse(targetType, simpleName, true); } catch { }
                }
                if (int.TryParse(valStr, out int iVal))
                    return Enum.ToObject(targetType, iVal);
            }
            if (targetType == typeof(double) || targetType == typeof(float) || targetType == typeof(decimal))
            {
                // MCP always uses an ungrouped decimal. Never interpret a German
                // decimal comma as a thousands separator on an English machine.
                string number = valStr.Replace(',', '.');
                if (targetType == typeof(double)) return double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (targetType == typeof(float)) return float.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
                return decimal.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            return Convert.ChangeType(valStr, targetType, CultureInfo.InvariantCulture);
        }

        static Type ResolveVisionProType(string toolTypeStr)
        {
            if (string.IsNullOrWhiteSpace(toolTypeStr)) return null;

            string fullTypeName = toolTypeStr;
            if (!fullTypeName.Contains("."))
            {
                // 1) 优先查 KB-verified 白名单（KnownTypes）
                if (KnownTypes.TryGetValue(toolTypeStr, out string mapped))
                {
                    fullTypeName = mapped;
                }
                else
                {
                    // 2) 启发式 fallback：Cog{X}Tool -> Cognex.VisionPro.{X}.Cog{X}Tool
                    string stripped = toolTypeStr.StartsWith("Cog", StringComparison.OrdinalIgnoreCase)
                        ? toolTypeStr.Substring(3) : toolTypeStr;
                    string moduleName = stripped.EndsWith("Tool", StringComparison.OrdinalIgnoreCase)
                        ? stripped.Substring(0, stripped.Length - 4) : stripped;
                    fullTypeName = $"Cognex.VisionPro.{moduleName}.{toolTypeStr}";
                }
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                Type t = asm.GetType(fullTypeName, false, true);
                if (t != null) return t;
            }

            string[] parts = fullTypeName.Split('.');
            if (parts.Length >= 3)
            {
                string dllFileName = $"{parts[0]}.{parts[1]}.{parts[2]}.dll";
                string dllPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, dllFileName);

                if (File.Exists(dllPath))
                {
                    try
                    {
                        Assembly loadedAsm = Assembly.LoadFrom(dllPath);
                        Type t = loadedAsm.GetType(fullTypeName, false, true);
                        if (t != null) return t;
                    }
                    catch (Exception ex) { Log($"[Error] Found the DLL, but failed to load the nested type: {ex.Message}"); }
                }
            }

            try
            {
#pragma warning disable CS0618
                Assembly gacAsm = Assembly.LoadWithPartialName($"{parts[0]}.{parts[1]}.{parts[2]}");
#pragma warning restore CS0618
                if (gacAsm != null)
                {
                    Type t = gacAsm.GetType(fullTypeName, false, true);
                    if (t != null) return t;
                }
            }
            catch { }

            return null;
        }

        static Type FindTypeInLoadedAssemblies(string typeName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic || asm.FullName.StartsWith("System") || asm.FullName.StartsWith("mscorlib")) continue;
                try
                {
                    Type t = asm.GetType(typeName, false, true);
                    if (t != null) return t;
                    t = asm.GetTypes().FirstOrDefault(x => x.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        static string HandleGetSetRequest(string mode, string toolName, string path, string val)
        {
            object tool = FindToolByName(toolName);
            if (tool == null) throw new KeyNotFoundException($"Tool '{toolName}' not found.{ToolListHint()}");

            string effectivePath = (path == "." || path == null) ? "" : path;

            if (!TryResolveProperty(tool, effectivePath, out object targetObj, out PropertyInfo prop))
                throw new ArgumentException($"Path '{path}' not found on target tool.");

            if (mode == "get")
            {
                object result = (prop != null) ? prop.GetValue(targetObj) : targetObj;
                if (result == null) return "null";

                Type t = result.GetType();
                if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal))
                    return Convert.ToString(result, CultureInfo.InvariantCulture);

                StringBuilder sb = new StringBuilder();
                sb.AppendLine($"[Structure: {t.Name}]");
                sb.AppendLine(new string('-', 60));
                sb.AppendLine($"{"Property Name",-35} | {"Type",-15} | {"Value/Detail"}");
                sb.AppendLine(new string('-', 60));
                AppendObjectStructure(sb, result, t, "", 0, 1);
                return sb.ToString();
            }
            else // mode == "set"
            {
                if (prop == null || !prop.CanWrite) return $"Error: Property '{path}' is read-only or invalid.";

                try
                {
                    object safeVal = SmartParseValue(prop.PropertyType, val);

                    prop.SetValue(targetObj, safeVal);
                    session.Save();
                    return $"Success: Set '{path}' to '{safeVal}'";
                }
                catch (Exception ex)
                {
                    Log($"[SetProperty Error] {ex}");
                    return $"Error setting property: {ex.Message}";
                }
            }
        }

        static bool TryResolveProperty(object root, string path, out object targetObj, out PropertyInfo targetProp)
        {
            targetObj = root; targetProp = null;
            if (string.IsNullOrWhiteSpace(path)) return true;

            string[] parts = PropertyPath.Split(path);
            object current = root;
            BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;

            for (int i = 0; i < parts.Length; i++)
            {
                if (current == null) return false;
                string part = parts[i];

                // "(System.Int32)" is a binding type cast; the value itself is unchanged.
                if (part.StartsWith("(") && part.EndsWith(")"))
                {
                    if (i == parts.Length - 1) { targetObj = current; targetProp = null; return true; }
                    continue;
                }

                if (part.Contains("[") && part.EndsWith("]"))
                {
                    if (!PropertyPath.TryIndex(current, part, out object found)) return false;
                    current = found;
                    if (i == parts.Length - 1) { targetObj = current; targetProp = null; return true; }
                }
                else if (part.EndsWith("()"))
                {
                    if (!PropertyPath.TryCallGetter(current, part, out object found)) return false;
                    current = found;
                    if (i == parts.Length - 1) { targetObj = current; targetProp = null; return true; }
                }
                else
                {
                    PropertyInfo p = current.GetType().GetProperty(part, flags);
                    if (p == null) return false;
                    if (i == parts.Length - 1) { targetObj = current; targetProp = p; return true; }
                    current = p.GetValue(current);
                }
            }
            targetObj = current;
            return true;
        }

        static void AppendObjectStructure(StringBuilder sb, object instance, Type type, string prefix, int currentDepth, int maxDepth)
        {
            if (currentDepth > maxDepth || instance == null) return;
            var props = GetCachedProperties(type)
                .Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name);

            foreach (var p in props)
            {
                if (p.Name.EndsWith("Changed") || p.Name == "Tag" || p.Name == "Parent") continue;
                string valStr = "";
                try
                {
                    object v = p.GetValue(instance);
                    if (v == null) valStr = "null";
                    else if (p.PropertyType.IsPrimitive || p.PropertyType == typeof(string) || p.PropertyType.IsEnum) valStr = Convert.ToString(v, CultureInfo.InvariantCulture);
                    else if (v is IEnumerable en && !(v is string))
                    {
                        int c = 0; foreach (var _ in en) c++; valStr = $"[Count={c}]";
                    }
                    else valStr = $"<{p.PropertyType.Name}>";
                }
                catch { valStr = "<Err>"; }

                sb.AppendLine($"{p.Name,-35} | {p.PropertyType.Name,-15} | {valStr}");
                if (currentDepth < maxDepth && (p.Name == "RunParams" || p.Name == "Operator" || p.Name == "Operators"))
                    try { AppendObjectStructure(p.GetValue(instance), p.PropertyType, "", currentDepth + 1, maxDepth, sb); } catch { }
            }
        }

        static void AppendObjectStructure(object instance, Type type, string prefix, int currentDepth, int maxDepth, StringBuilder sb)
            => AppendObjectStructure(sb, instance, type, prefix, currentDepth, maxDepth);

        // 错误消息附带当前可用工具列表，让 AI 不用试错
        static string ToolListHint()
        {
            var graph = session.Graph;
            if (graph.Count == 0) return " (no tools loaded - call vpp_load_file first)";
            var keys = graph.Keys.Take(12).Select(k => $"'{k}'");
            string more = graph.Count > 12 ? $", +{graph.Count - 12} more" : "";
            return $" Available tools: [{string.Join(", ", keys)}{more}]";
        }

        private static PropertyInfo[] GetCachedProperties(Type type)
        {
            if (!typePropertiesCache.TryGetValue(type, out var props))
            {
                props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                typePropertiesCache[type] = props;
            }
            return props;
        }
    }
}
