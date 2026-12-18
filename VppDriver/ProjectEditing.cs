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
    // Direct-edit operations (tools, terminals, bindings, items, methods). Not available in review mode.
    partial class Program
    {
        static string CreateDataBinding(string parentName, JArray constructorArgs)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            if (container is CogDataBindingsCollection bindings)
            {
                if (constructorArgs == null || constructorArgs.Count != 4)
                    return "Error: DataBinding requires 4 arguments (SourceObj, SourcePath, DestObj, DestPath).";

                try
                {
                    object srcObj = FindToolByName(constructorArgs[0].ToString());
                    if (srcObj == null) return "Error: Source tool not found." + ToolListHint();
                    string srcPath = constructorArgs[1].ToString();
                    object destObj = FindToolByName(constructorArgs[2].ToString());
                    if (destObj == null) return "Error: Destination tool not found." + ToolListHint();
                    string destPath = constructorArgs[3].ToString();

                    // 🔥 --- SMART TERMINAL RESOLVER (User Request) --- 🔥
                    // 1. Resolve DESTINATION Terminal (Inputs.Item["GUID"].Value)
                    if (destObj is CogToolBlock destBlock)
                    {
                        foreach (CogToolBlockTerminal term in destBlock.Inputs)
                        {
                            if (term.Name == destPath)
                            {
                                destPath = $"Inputs.Item[\"{term.ID}\"].Value.({term.ValueType.FullName})";
                                break;
                            }
                        }
                    }

                    if (!ReferenceEquals(bindings.Parent, destObj))
                        return "Error: The binding collection must belong to the destination object.";

                    // An external connection reads Outputs. An internal connection
                    // may instead forward this block's Inputs to a child tool.
                    if (srcObj is CogToolBlock srcBlock)
                    {
                        var output = srcBlock.Outputs.Cast<CogToolBlockTerminal>().FirstOrDefault(t => t.Name == srcPath);
                        var input = srcBlock.Inputs.Cast<CogToolBlockTerminal>().FirstOrDefault(t => t.Name == srcPath);
                        if (input != null && output != null)
                            return "Error: Ambiguous terminal. Specify the full Inputs or Outputs path.";
                        var term = output ?? input;
                        if (term != null)
                        {
                            var direction = output == null ? "Inputs" : "Outputs";
                            srcPath = $"{direction}.Item[\"{term.ID}\"].Value.({term.ValueType.FullName})";
                        }
                    }

                    var added = bindings.IndexOf(destPath) >= 0
                        ? bindings.Replace(destPath, srcObj, srcPath) : bindings.Add(destPath, srcObj, srcPath);
                    if (added.UpdateException != null)
                        throw new InvalidOperationException("Binding update failed: " + added.UpdateException.Message);
                    session.Save();
                    return $"Success: Added Binding ({srcPath} -> {destObj.GetType().Name}.{destPath}) to '{parentName}'.";
                }
                catch (Exception ex)
                {
                    session.Clear();
                    return $"Error creating binding: {ex.Message}";
                }
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogDataBindingsCollection.";
        }

        static string CreateTerminal(string parentName, string toolTypeName, string newToolName, JArray constructorArgs)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.{TypeCandidatesHint(toolTypeName)}";

            if (container is CogToolBlockTerminalCollection termCollection)
            {
                if (constructorArgs == null || constructorArgs.Count < 1)
                    return "Error: Creating a terminal requires at least 1 argument (the DataType string).";

                string dataTypeName = constructorArgs[0].ToString();
                Type dataType = ResolveVisionProType(dataTypeName);
                if (dataType == null) return $"Error: Could not resolve terminal data type '{dataTypeName}'.{TypeCandidatesHint(dataTypeName)}";

                // CogToolBlockTerminal(string name, Type valueType)
                object terminal = Activator.CreateInstance(toolType, new object[] { newToolName, dataType });

                termCollection.Add((CogToolBlockTerminal)terminal);
                session.Save();
                return $"Success: Created Terminal '{newToolName}' ({dataType.Name}) in '{parentName}'.";
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogToolBlockTerminalCollection.";
        }

        static string CreateStandardTool(string parentName, string toolTypeName, string newToolName)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;
            container = UnwrapToToolCollection(container);

            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.{TypeCandidatesHint(toolTypeName)}";

            if (container is CogToolCollection toolCollection)
            {
                try
                {
                    ICogTool newTool = (ICogTool)Activator.CreateInstance(toolType);
                    if (!string.IsNullOrEmpty(newToolName)) newTool.Name = newToolName;

                    toolCollection.Add(newTool);
                    session.Save();

                    return $"Success: Created '{newTool.Name}' ({toolType.Name}) in '{parentName}'.";
                }
                catch (Exception ex) { return $"Error: {ex.Message}"; }
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogToolCollection.";
        }

        static string AddGenericItem(string parentName, string toolTypeName, JArray constructorArgs)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.{TypeCandidatesHint(toolTypeName)}";

            MethodInfo addMethod = container.GetType().GetMethod("Add");
            if (addMethod != null)
            {
                int argCount = constructorArgs?.Count ?? 0;
                object newItem = null;

                if (toolType.IsEnum || toolType.IsPrimitive || toolType == typeof(string))
                {
                    if (argCount == 1)
                    {
                        try { newItem = SmartParseValue(toolType, constructorArgs[0].ToString()); }
                        catch { return $"Error: Failed to parse '{constructorArgs[0]}' as {toolType.Name}."; }
                    }
                    else return $"Error: Adding a value type ({toolType.Name}) requires exactly 1 argument.";
                }
                else
                {
                    foreach (var ctor in toolType.GetConstructors())
                    {
                        var parameters = ctor.GetParameters();
                        if (parameters.Length == argCount)
                        {
                            try
                            {
                                object[] ctorParams = new object[argCount];
                                for (int i = 0; i < argCount; i++)
                                    ctorParams[i] = SmartParseValue(parameters[i].ParameterType, constructorArgs[i].ToString());
                                newItem = ctor.Invoke(ctorParams);
                                break;
                            }
                            catch { /* 继续尝试下一个构造函数 */ }
                        }
                    }

                    if (newItem == null && argCount == 0)
                        try { newItem = Activator.CreateInstance(toolType); } catch { }
                }

                if (newItem != null)
                {
                    addMethod.Invoke(container, new object[] { newItem });
                    session.Save();
                    return $"Success: Added '{newItem}' ({toolType.Name}) to '{parentName}'.";
                }
                else return $"Error: No matching constructor found for '{toolTypeName}' with {argCount} arguments.";
            }
            return $"Error: Container type '{container.GetType().Name}' is not supported for adding items.";
        }

        static string RemoveTool(string parentName, string toolName)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;
            // 注意: 这里不能盲 unwrap, 因为 CogJobManager.JobRemove 需要 mgr 本身 (line 700)
            // 仅当 container 是 CogToolBlock/CogToolGroup/CogJob 时才 unwrap 到 .Tools
            if (!(container is CogJobManager)) container = UnwrapToToolCollection(container);

            object toolToRemove = FindToolByName(toolName);
            if (toolToRemove == null) return $"Error: Tool '{toolName}' not found in cache.{ToolListHint()}";

            if (container is CogToolCollection toolCollection)
            {
                try
                {
                    if (toolToRemove is ICogTool cogTool)
                    {
                        toolCollection.Remove(cogTool);
                        session.Save();
                        return $"Success: Removed '{toolName}' from '{parentName}'.";
                    }
                    return $"Error: Object '{toolName}' is not an ICogTool.";
                }
                catch (Exception ex) { return $"Error removing tool: {ex.Message}"; }
            }
            else if (container is CogJobManager mgr)
            {
                try
                {
                    if (!(toolToRemove is CogJob job) || !Enumerable.Range(0, mgr.JobCount).Any(i => ReferenceEquals(mgr.Job(i), job)))
                        return "Error: Selected job is not in the requested manager.";
                    mgr.JobRemove(job.Name);
                    session.Save();
                    return $"Success: Removed CogJob '{toolName}' from '{parentName}'.";
                }
                catch (Exception ex) { return $"Error removing job: {ex.Message}"; }
            }
            return $"Error: Container '{parentName}' type '{container.GetType().Name}' is not a CogToolCollection or CogJobManager.";
        }

        static string RemoveDataBinding(string parentName, JArray args)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            if (container is CogDataBindingsCollection bindings)
            {
                // Support clearing all bindings
                if (args != null && args.Count == 1 && args[0].ToString().Equals("CLEAR", StringComparison.OrdinalIgnoreCase))
                {
                    bindings.Clear();
                    session.Save();
                    return $"Success: Cleared all bindings from '{parentName}'.";
                }

                if (args == null || args.Count < 2)
                    return "Error: RemoveBinding requires 2 arguments (DestObjName, DestPath) or 1 argument 'CLEAR'.";

                try
                {
                    string destNameOrRef = args[0].ToString();
                    object destObj = SmartParseValue(typeof(object), destNameOrRef);
                    if (destObj is string)
                    {
                        object potentialTool = FindToolByName(destNameOrRef);
                        if (potentialTool != null) destObj = potentialTool;
                    }

                    string destPath = args[1].ToString();

                    CogDataBinding toRemove = null;
                    foreach (CogDataBinding b in bindings)
                    {
                        if (b.Destination == destObj && b.DestinationPath == destPath)
                        {
                            toRemove = b;
                            break;
                        }
                    }

                    if (toRemove != null)
                    {
                        bindings.Remove(toRemove);
                        session.Save();
                        return $"Success: Removed Binding for '{destNameOrRef}.{destPath}' from '{parentName}'.";
                    }
                    else
                    {
                        return $"Warning: No binding found for '{destNameOrRef}.{destPath}' in '{parentName}'.";
                    }
                }
                catch (Exception ex)
                {
                    return $"Error removing binding: {ex.Message}";
                }
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogDataBindingsCollection.";
        }

        static string InvokeMethod(string toolName, string path, string methodName, JArray args)
        {
            try
            {
                object tool = FindToolByName(toolName);
                if (tool == null) return $"Error: Tool '{toolName}' not found.{ToolListHint()}";

                string effectivePath = (path == "." || path == null) ? "" : path;

                if (!TryResolveProperty(tool, effectivePath, out object targetObj, out PropertyInfo prop))
                    return $"Error: Path '{path}' not found on target tool '{toolName}'.";

                object methodTarget = (prop != null) ? prop.GetValue(targetObj) : targetObj;
                if (methodTarget == null) return $"Error: The object at path '{path}' is null.";

                int argCount = args?.Count ?? 0;
                MethodInfo targetMethod = null;
                object[] methodArgs = null;

                // Find the best matching method overload
                foreach (var m in methodTarget.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase))
                {
                    if (m.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase))
                    {
                        var parameters = m.GetParameters();
                        if (parameters.Length == argCount)
                        {
                            try
                            {
                                methodArgs = new object[argCount];
                                for (int i = 0; i < argCount; i++)
                                    methodArgs[i] = SmartParseValue(parameters[i].ParameterType, args[i].ToString());

                                targetMethod = m;
                                break;
                            }
                            catch { /* Parameter mismatch, try next overload */ }
                        }
                    }
                }

                if (targetMethod == null) return $"Error: Method '{methodName}' with {argCount} arguments not found on {methodTarget.GetType().Name}.";

                object result = targetMethod.Invoke(methodTarget, methodArgs);
                session.Save();

                return result != null
                    ? $"Success: Method '{methodName}' invoked. Returned: {result}"
                    : $"Success: Method '{methodName}' invoked successfully.";
            }
            catch (Exception ex)
            {
                return $"Error invoking method: {ex.InnerException?.Message ?? ex.Message}";
            }
        }

        // 把"持有 Tools 集合的容器对象"自动解包成 .Tools (CogToolCollection)
        // AI 写 "CogJob1" / "CogJob1.VisionTool" / "CogJob1.VisionTool.Tools" 三种都能命中
        static object UnwrapToToolCollection(object container)
        {
            if (container is CogToolBlock tb) return tb.Tools;
            if (container is CogToolGroup tg) return tg.Tools;
            if (container is CogJob job)
            {
                if (job.VisionTool == null) job.VisionTool = new CogToolGroup();
                if (job.VisionTool is CogToolGroup vt) return vt.Tools;
            }
            return container;
        }

        static bool TryResolveContainer(string parentName, out object container, out string errorMsg)
        {
            container = null; errorMsg = "";
            string rootName = parentName; string subPath = "";

            if (parentName.Contains("."))
            {
                string[] parts = parentName.Split(new[] { '.' }, 2);
                rootName = parts[0]; subPath = parts[1];
            }

            object rootTool = FindToolByName(rootName);
            if (rootTool == null) { errorMsg = $"Error: Parent tool '{rootName}' not found.{ToolListHint()}"; return false; }

            if (string.IsNullOrEmpty(subPath))
            {
                if (rootTool is CogToolBlock tb) container = tb.Tools;
                else if (rootTool is CogToolGroup tg) container = tg.Tools;
                else if (rootTool is CogJobManager mgr) container = mgr;
                else if (rootTool is CogJob job)
                {
                    if (job.VisionTool == null) job.VisionTool = new CogToolGroup();
                    if (job.VisionTool is CogToolGroup jtg) container = jtg.Tools;
                }
            }
            else
            {
                if (TryResolveProperty(rootTool, subPath, out object resolvedObj, out PropertyInfo prop))
                {
                    // FIX: TryResolveProperty returns the object that HAS the property (targetObj)
                    // and the PropertyInfo itself. We need the VALUE of that property.
                    if (prop != null)
                        container = prop.GetValue(resolvedObj);
                    else
                        container = resolvedObj; // It was a direct object reference
                }
                else { errorMsg = $"Error: Could not resolve container path '{subPath}' on '{rootName}'."; return false; }
            }

            if (container == null) { errorMsg = "Error: Target container is null or invalid."; return false; }
            return true;
        }
    }
}
