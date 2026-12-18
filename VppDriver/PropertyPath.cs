using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;

namespace VppDriver
{
    /// <summary>
    /// Property paths as agents write them. vpp_snapshot shows VisionPro's own binding syntax,
    /// e.g. <c>RunParams.RunTimeMeasures.Item[0]</c> or <c>Inputs.Item["GUID"].Value</c>, so
    /// <c>Item[...]</c> must index the current collection like <c>RunTimeMeasures[0]</c> does.
    /// </summary>
    internal static class PropertyPath
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;

        /// <summary>Splits on dots outside brackets, parentheses and quotes.</summary>
        internal static string[] Split(string path)
        {
            var parts = new List<string>();
            var part = new StringBuilder();
            int depth = 0;
            bool quoted = false;
            foreach (char c in path ?? "")
            {
                if (c == '"') quoted = !quoted;
                else if (!quoted && (c == '[' || c == '(')) depth++;
                else if (!quoted && (c == ']' || c == ')')) depth = Math.Max(0, depth - 1);
                if (c == '.' && depth == 0 && !quoted)
                {
                    if (part.Length > 0) parts.Add(part.ToString());
                    part.Clear();
                }
                else part.Append(c);
            }
            if (part.Length > 0) parts.Add(part.ToString());
            return parts.ToArray();
        }

        /// <summary>Resolves one <c>Name[key]</c>, <c>Item[key]</c> or <c>[key]</c> segment.</summary>
        internal static bool TryIndex(object current, string part, out object found)
        {
            found = null;
            int open = part.IndexOf('[');
            if (current == null || open < 0 || !part.EndsWith("]", StringComparison.Ordinal)) return false;
            string name = part.Substring(0, open);
            string key = part.Substring(open + 1, part.Length - open - 2).Trim();

            object collection;
            if (name.Length == 0) collection = current;
            else
            {
                var property = current.GetType().GetProperties(Flags)
                    .FirstOrDefault(p => p.GetIndexParameters().Length == 0 && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                if (property != null) collection = property.GetValue(current);
                else if (string.Equals(name, "Item", StringComparison.OrdinalIgnoreCase)) collection = current;
                else return false;
            }
            if (collection == null) return false;

            if (key.Length >= 2 && key[0] == '"' && key[key.Length - 1] == '"')
                return TryStringKey(collection, key.Substring(1, key.Length - 2), out found);
            if (!int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) || index < 0) return false;
            if (collection is IList list)
            {
                if (index >= list.Count) return false;
                found = list[index];
                return found != null;
            }
            var intIndexer = Indexer(collection, typeof(int));
            if (intIndexer != null)
            {
                try { found = intIndexer.GetValue(collection, new object[] { index }); }
                catch (TargetInvocationException) { return false; }
                return found != null;
            }
            if (collection is IEnumerable items)
            {
                int i = 0;
                foreach (var item in items) if (i++ == index) { found = item; return item != null; }
            }
            return false;
        }

        private static bool TryStringKey(object collection, string key, out object found)
        {
            found = null;
            var indexer = Indexer(collection, typeof(string));
            if (indexer != null)
            {
                // VisionPro collections throw for an unknown key; that is "not found", not a crash.
                try { found = indexer.GetValue(collection, new object[] { key }); }
                catch (TargetInvocationException) { return false; }
                return found != null;
            }
            if (collection is IDictionary map && map.Contains(key))
            {
                found = map[key];
                return found != null;
            }
            return false;
        }

        private static PropertyInfo Indexer(object collection, Type keyType) =>
            collection.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(p => p.Name == "Item" && p.GetIndexParameters() is var ps && ps.Length == 1 && ps[0].ParameterType == keyType);

        /// <summary>
        /// Calls a parameterless <c>Get…()</c> segment such as <c>GetPose()</c> or <c>GetBlobs()</c>, the
        /// syntax VisionPro uses in binding paths. Only query methods named Get* are allowed, so a path
        /// can never run, train or change a tool.
        /// </summary>
        internal static bool TryCallGetter(object current, string part, out object found)
        {
            found = null;
            if (current == null || !part.EndsWith("()", StringComparison.Ordinal)) return false;
            string name = part.Substring(0, part.Length - 2);
            if (!name.StartsWith("Get", StringComparison.Ordinal) || name.Length == 3) return false;
            var method = current.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == 0 && m.ReturnType != typeof(void));
            if (method == null) return false;
            try { found = method.Invoke(current, null); }
            catch (TargetInvocationException) { return false; }
            return true;
        }
    }
}
