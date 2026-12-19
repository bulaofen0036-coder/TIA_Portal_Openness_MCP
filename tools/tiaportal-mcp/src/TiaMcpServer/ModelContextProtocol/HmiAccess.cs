using System;
using System.Collections;
using System.Linq;
using System.Reflection;

namespace TiaMcpServer.ModelContextProtocol
{
    // Kept independent of Openness so the same lookup code can run against synthetic objects.
    internal static class HmiAccess
    {
        private static object? Property(object obj, string name) =>
            obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);

        public static object TextTarget(IEnumerable items, string? culture)
        {
            // Omitted culture keeps the existing default. An explicit language must match exactly.
            var wanted = culture == null ? "zh-CN" : culture.Trim();
            if (wanted.Length == 0) throw new ArgumentException("culture must be a non-empty language tag.");
            object? first = null, match = null;
            foreach (var row in items)
            {
                if (row == null) continue;
                first ??= row;
                var language = Property(row, "Language");
                var tag = (language == null ? null : Property(language, "Culture")) ?? Property(row, "Culture");
                if (!string.Equals(tag?.ToString(), wanted, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) throw new InvalidOperationException($"Ambiguous text culture '{wanted}'.");
                match = row;
            }
            return match ?? (culture == null ? first : null)
                ?? throw new InvalidOperationException($"Text culture '{wanted}' not found. Check the project languages.");
        }

        public static void WriteText(IEnumerable items, string? culture, string html, Func<object, string, bool> write)
        {
            var target = TextTarget(items, culture);
            if (!write(target, html)) throw new InvalidOperationException("Text write failed.");
            if (culture != null && !string.Equals(Property(target, "Text") as string, html, StringComparison.Ordinal))
                throw new InvalidOperationException($"Text written for '{culture}' but readback differs. Check the stored markup.");
        }

        public const string EventHelp = "eventType: Down (press), Up (release), Tapped (click), Activated, Deactivated, KeyDown, KeyUp, ContextTapped, None. Use a named event supported by the current control.";

        public static object ButtonEvent(object handlers, string eventType,
            Func<MethodInfo, object, object[], object?>? create, out bool created, out object value)
        {
            created = false;
            var type = handlers.GetType();
            var find = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .SingleOrDefault(m => m.Name == "Find" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum)
                ?? throw new InvalidOperationException($"Find(enum) unavailable on {type.Name}.");
            var enumType = find.GetParameters()[0].ParameterType;
            var names = Enum.GetNames(enumType);
            var name = names.FirstOrDefault(n => string.Equals(n, eventType?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (name == null) throw new ArgumentException($"Unknown eventType '{eventType}'. Valid names: {string.Join(", ", names)}.");
            value = Enum.Parse(enumType, name);
            var args = new[] { value };
            var existing = find.Invoke(handlers, args);
            if (existing != null) return existing;
            if (create == null) throw new MissingMemberException($"Button event '{name}' not found. No handler was created.");
            var method = type.GetMethod("Create", new[] { enumType })
                ?? throw new InvalidOperationException($"Create({enumType.Name}) unavailable on {type.Name}.");
            var handler = create(method, handlers, args)
                ?? throw new InvalidOperationException($"Create returned null for event '{name}'.");
            created = true;
            return handler;
        }

        public static object? ReadPath(object root, string path)
        {
            object? current = root;
            foreach (var part in (path ?? "").Split('.'))
            {
                if (string.IsNullOrWhiteSpace(part))
                    throw new ArgumentException($"Empty property name in '{path}'.");
                if (part.Contains("[") || part.Contains("]"))
                    throw new ArgumentException($"Indexing is not supported in '{path}'. Use dotted properties or ListObjectChildren.");
                if (current == null) throw new MissingMemberException($"Cannot read '{part}' in '{path}' because its parent is null.");
                var property = current.GetType().GetProperty(part, BindingFlags.Public | BindingFlags.Instance);
                if (property == null || !property.CanRead || property.GetIndexParameters().Length != 0)
                    throw new MissingMemberException($"No readable non-indexed property '{part}' in '{path}'.");
                current = property.GetValue(current);
            }
            return current;
        }
    }
}
