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
using System.Text.RegularExpressions;
namespace VppDriver
{
    // Direct-edit operations (tools, terminals, bindings, items, methods). Not available in review mode.
    partial class Program
    {
        const string BindingHint = " Bindings: args = [source tool, source path, destination tool, destination path], e.g."
            + " [\"Task\", \"Inputs.InputImage\", \"Locator\", \"InputImage\"] or [\"Locator\", \"Results.Item[0].GetPose()\", \"Fixture\", \"RunParams.UnfixturedFromFixturedTransform\"]"
            + " or [\"Blobs\", \"Results.GetBlobs().Count\", \"Task\", \"Outputs.Count\"]. The binding is stored on the destination; target_name is optional.";

        // A ToolBlock terminal by "Inputs.X", "Outputs.X" or a bare name that is unique across both.
        static CogToolBlockTerminal Terminal(CogToolBlock block, string path, out bool output, out string error)
        {
            output = false; error = null;
            string name = path;
            bool? wantOutput = null;
            if (path.StartsWith("Inputs.", StringComparison.Ordinal) && !path.StartsWith("Inputs.Item[", StringComparison.Ordinal)) { name = path.Substring(7); wantOutput = false; }
            else if (path.StartsWith("Outputs.", StringComparison.Ordinal) && !path.StartsWith("Outputs.Item[", StringComparison.Ordinal)) { name = path.Substring(8); wantOutput = true; }
            var input = wantOutput == true ? null : block.Inputs.Cast<CogToolBlockTerminal>().FirstOrDefault(t => t.Name == name);
            var outputTerminal = wantOutput == false ? null : block.Outputs.Cast<CogToolBlockTerminal>().FirstOrDefault(t => t.Name == name);
            if (input != null && outputTerminal != null) { error = $"'{name}' is both an input and an output of '{block.Name}'. Write Inputs.{name} or Outputs.{name}."; return null; }
            if (wantOutput != null && input == null && outputTerminal == null)
                error = $"'{block.Name}' has no {(wantOutput == true ? "output" : "input")} terminal '{name}'.";
            output = outputTerminal != null;
            return outputTerminal ?? input;
        }

        static string CreateDataBinding(string parentName, JArray constructorArgs)
        {
            if (constructorArgs == null || constructorArgs.Count != 4)
                return "Error: DataBinding requires 4 arguments." + BindingHint;
            object srcObj = FindToolByName(constructorArgs[0].ToString());
            if (srcObj == null) return $"Error: Source tool '{constructorArgs[0]}' not found.{ToolListHint()}{BindingHint}";
            string srcPath = constructorArgs[1].ToString();
            object destObj = FindToolByName(constructorArgs[2].ToString());
            if (destObj == null) return $"Error: Destination tool '{constructorArgs[2]}' not found.{ToolListHint()}{BindingHint}";
            string destPath = constructorArgs[3].ToString();

            // A ToolBlock output is written by a binding on the Outputs collection (a tool of its own),
            // an input by a binding on the block. Terminal paths use the terminal ID, as QuickBuild does.
            object owner = destObj;
            if (destObj is CogToolBlock destBlock)
            {
                var term = Terminal(destBlock, destPath, out bool isOutput, out string error);
                if (error != null) return "Error: " + error + BindingHint;
                if (term != null && isOutput) { owner = destBlock.Outputs; destPath = $"Item[\"{term.ID}\"].Value.({term.ValueType.FullName})"; }
                else if (term != null) destPath = $"Inputs.Item[\"{term.ID}\"].Value.({term.ValueType.FullName})";
            }
            if (srcObj is CogToolBlock srcBlock)
            {
                var term = Terminal(srcBlock, srcPath, out bool isOutput, out string error);
                if (error != null) return "Error: " + error + BindingHint;
                if (term != null) srcPath = $"{(isOutput ? "Outputs" : "Inputs")}.Item[\"{term.ID}\"].Value.({term.ValueType.FullName})";
            }
            if (!(owner is ICogTool ownerTool) || ownerTool.DataBindings == null)
                return $"Error: '{constructorArgs[2]}' ({destObj.GetType().Name}) cannot hold data bindings.{BindingHint}";
            var bindings = ownerTool.DataBindings;
            try
            {
                var added = bindings.IndexOf(destPath) >= 0
                    ? bindings.Replace(destPath, srcObj, srcPath) : bindings.Add(destPath, srcObj, srcPath);
                // Before the source runs, Results and similar values are null: VisionPro reports
                // "'Results' is Nothing". That binding is valid; an unknown member is "is invalid".
                string pending = null;
                if (added.UpdateException != null)
                {
                    string why = added.UpdateException.Message;
                    if (why.IndexOf(" is Nothing", StringComparison.OrdinalIgnoreCase) < 0)
                        throw new InvalidOperationException("Binding update failed: " + why);
                    pending = $" The source value is not available yet ({why}); run the ToolBlock and check the destination.";
                }
                session.Save();
                return $"Success: Added Binding ({constructorArgs[0]}.{srcPath} -> {constructorArgs[2]}.{destPath}).{pending}";
            }
            catch (Exception ex)
            {
                // The collection may hold the rejected binding; return to the last saved project.
                return $"Error creating binding: {ex.Message} {session.Reload()}{BindingHint}";
            }
        }

        static string CreateTerminal(string parentName, string toolTypeName, string newToolName, JArray constructorArgs)
        {
            // Accept the forms agents try first: parent "Task" + tool_type "Output", or parent "Task.Outputs".
            string direction = null;
            string blockName = parentName ?? "";
            foreach (string suffix in new[] { ".Inputs", ".Outputs" })
                if (blockName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    direction = suffix.Substring(1);
                    blockName = blockName.Substring(0, blockName.Length - suffix.Length);
                }
            string kind = (toolTypeName ?? "").Trim();
            if (Regex.IsMatch(kind, "^(Input|Inputs|InputTerminal)$", RegexOptions.IgnoreCase)) direction = "Inputs";
            else if (Regex.IsMatch(kind, "^(Output|Outputs|OutputTerminal)$", RegexOptions.IgnoreCase)) direction = "Outputs";
            if (direction != null && FindToolByName(blockName) is CogToolBlock block)
            {
                if (string.IsNullOrWhiteSpace(newToolName)) return "Error: new_tool_name is the terminal name.";
                if (constructorArgs == null || constructorArgs.Count < 1)
                    return "Error: args must hold the terminal data type, e.g. [\"System.Int32\"] or [\"Cognex.VisionPro.ICogImage\"].";
                string typeName = constructorArgs[0].ToString();
                Type valueType = ResolveVisionProType(typeName);
                if (valueType == null) return $"Error: Could not resolve terminal data type '{typeName}'.{TypeCandidatesHint(typeName)}";
                var terminals = direction == "Inputs" ? block.Inputs : block.Outputs;
                if (terminals.Cast<CogToolBlockTerminal>().Any(t => t.Name == newToolName))
                    return $"Error: '{blockName}' already has an {direction.TrimEnd('s').ToLowerInvariant()} terminal '{newToolName}'.";
                terminals.Add(new CogToolBlockTerminal(newToolName, valueType));
                session.Save();
                return $"Success: Created {direction.TrimEnd('s').ToLowerInvariant()} terminal '{newToolName}' ({valueType.Name}) on '{blockName}'.";
            }

            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg + TerminalHint;
            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.{TypeCandidatesHint(toolTypeName)}{TerminalHint}";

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
            return $"Error: Container type '{container.GetType().Name}' is not CogToolBlockTerminalCollection.{TerminalHint}";
        }

        const string TerminalHint = " Terminals: parent_name = ToolBlock name, tool_type = \"Input\" or \"Output\", new_tool_name = terminal name, args = [data type].";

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

                if (result is ICollection items)
                    return $"Success: Method '{methodName}' invoked. Returned {result.GetType().Name} with Count={items.Count}. Read items with vpp_get_property, e.g. path \"{(string.IsNullOrEmpty(effectivePath) ? "" : effectivePath + ".")}{methodName}().Item[0]\" for parameterless Get* methods.";
                return result != null
                    ? $"Success: Method '{methodName}' invoked. Returned: {ToolInspector.Format(result)}"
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
