using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TiaMcpServer.ModelContextProtocol;

namespace TiaMcpServer.Siemens
{
    public partial class Portal
    {
        /// <summary>
        /// Read-only dump of Unified screen items including nested bindings/scripts.
        /// Added as an in-process MCP tool so external helper EXEs are not needed (and no extra TIA Openness whitelist entry).
        /// </summary>
        public ResponseMessage DumpUnifiedHmiScreenBindings(string hmiSoftwarePath, string screenName, string itemTypes = "", int offset = 0, int limit = 0, string outputPath = "")
        {
            return RunHmiStepTool("DumpUnifiedHmiScreenBindings", meta =>
            {
                if (IsProjectNull())
                    throw new InvalidOperationException("No project is open. Attach or open the project first.");

                var sw = ResolveHmiSoftwareOrThrow(hmiSoftwarePath);
                var screen = TryFindScreenByName(sw, screenName);
                if (screen == null)
                    throw new InvalidOperationException($"HMI screen not found: '{screenName}' in '{hmiSoftwarePath}'.");

                var rawItems = TryGetPropertyValue(screen, "ScreenItems");
                if (rawItems == null || !(rawItems is IEnumerable))
                    throw new InvalidOperationException($"ScreenItems not found on screen '{screenName}'.");

                var all = new List<object>();
                foreach (var it in (IEnumerable)rawItems)
                    if (it != null) all.Add(it);

                var filters = new HashSet<string>(
                    (itemTypes ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim()).Where(x => x.Length > 0),
                    StringComparer.OrdinalIgnoreCase);
                var filtered = new List<object>();
                foreach (var it in all)
                {
                    var tn = it.GetType().Name;
                    var full = it.GetType().FullName ?? tn;
                    if (filters.Count == 0 || filters.Contains(tn) || filters.Contains(full)) filtered.Add(it);
                }

                int off = Math.Max(0, offset);
                if (off > filtered.Count) off = filtered.Count;
                int take = limit > 0 ? Math.Min(limit, filtered.Count - off) : filtered.Count - off;
                var itemsArr = new JsonArray();
                foreach (var it in filtered.Skip(off).Take(take))
                    itemsArr.Add(BuildHmiBindingItem(it));

                var screenNameActual = TryGetPropertyValue(screen, "Name")?.ToString() ?? screenName;
                var doc = new JsonObject
                {
                    ["hmiSoftwarePath"] = hmiSoftwarePath,
                    ["screenName"] = screenNameActual,
                    ["screenType"] = screen.GetType().Name,
                    ["width"] = ToBindingsJsonScalar(TryGetPropertyValue(screen, "Width")),
                    ["height"] = ToBindingsJsonScalar(TryGetPropertyValue(screen, "Height")),
                    ["totalItems"] = all.Count,
                    ["filteredItems"] = filtered.Count,
                    ["offset"] = off,
                    ["returnedItems"] = itemsArr.Count,
                    ["itemTypes"] = string.Join(",", filters.ToArray()),
                    ["items"] = itemsArr
                };

                meta["totalItems"] = all.Count;
                meta["filteredItems"] = filtered.Count;
                meta["offset"] = off;
                meta["returnedItems"] = itemsArr.Count;

                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    var fullPath = Path.GetFullPath(outputPath);
                    var dir = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var json = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(fullPath, json, new UTF8Encoding(false));
                    meta["outputPath"] = fullPath;
                    meta["bytes"] = Encoding.UTF8.GetByteCount(json);
                    return $"Wrote {itemsArr.Count} of {filtered.Count} filtered items ({all.Count} total) from '{hmiSoftwarePath}:{screenNameActual}' to '{fullPath}'.";
                }

                meta["screen"] = new JsonObject
                {
                    ["hmiSoftwarePath"] = hmiSoftwarePath,
                    ["screenName"] = screenNameActual,
                    ["screenType"] = screen.GetType().Name,
                    ["width"] = ToBindingsJsonScalar(TryGetPropertyValue(screen, "Width")),
                    ["height"] = ToBindingsJsonScalar(TryGetPropertyValue(screen, "Height")),
                    ["totalItems"] = all.Count,
                    ["filteredItems"] = filtered.Count
                };
                meta["items"] = itemsArr;
                return $"Read items [{off}..{off + take - 1}] of {filtered.Count} filtered ({all.Count} total) from '{hmiSoftwarePath}:{screenNameActual}'.";
            });
        }

        private static JsonObject BuildHmiBindingItem(object item)
        {
            var o = new JsonObject();
            var t = item.GetType();
            o["name"] = TryGetPropertyValue(item, "Name")?.ToString() ?? "";
            o["type"] = t.Name;
            o["typeFullName"] = t.FullName ?? t.Name;

            foreach (var prop in new[] { "Visible", "Enabled", "Left", "Top", "Width", "Height", "ProcessValue", "OutputFormat", "ResourceList", "SelectedIndex", "IOFieldType", "IsAlternateState", "RequireExplicitUnlock", "Authorization", "HotKey", "Hotkey" })
            {
                try
                {
                    var v = TryGetPropertyValue(item, prop);
                    if (v != null) o[prop] = ToBindingsJsonScalar(v);
                }
                catch (Exception ex) { o[prop] = "<read error: " + ex.GetType().Name + ">"; }
            }

            foreach (var prop in new[] { "Text", "AlternateText", "ToolTipText" })
            {
                var mlt = TryGetPropertyValue(item, prop);
                if (mlt == null) continue;
                var txt = ResolveBindingsText(mlt);
                if (!string.IsNullOrEmpty(txt)) o[prop] = txt;
            }

            var ib = TryGetPropertyValue(item, "InputBehavior");
            if (ib != null)
            {
                var j = ToBindingsJson(ib, 0);
                if (j is JsonObject jo && jo.Count > 0) o["InputBehavior"] = jo;
            }

            foreach (var coll in new[] { "Dynamizations", "EventHandlers", "PropertyEventHandlers", "PressedStateTags" })
            {
                var c = TryGetPropertyValue(item, coll);
                if (c == null || c is string || !(c is IEnumerable)) continue;
                var arr = new JsonArray();
                foreach (var sub in (IEnumerable)c)
                {
                    if (sub == null) continue;
                    arr.Add(ToBindingsJson(sub, 0));
                }
                if (arr.Count > 0) o[coll] = arr;
            }
            return o;
        }

        private static JsonNode? ToBindingsJsonScalar(object? v)
        {
            if (v == null) return null;
            if (v is string s) return JsonValue.Create(s);
            if (v is bool b) return JsonValue.Create(b);
            if (v is byte || v is sbyte || v is short || v is ushort || v is int || v is uint || v is long || v is ulong)
                return JsonValue.Create(Convert.ToInt64(v));
            if (v is float || v is double || v is decimal)
                return JsonValue.Create(Convert.ToDouble(v));
            if (v.GetType().IsEnum) return JsonValue.Create(v.ToString());
            if (v is DateTime dt) return JsonValue.Create(dt.ToString("o"));
            return JsonValue.Create(v.ToString());
        }

        private static string CleanBindingsText(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var noTags = Regex.Replace(raw, "<[^>]+>", " ");
            return WebUtility.HtmlDecode(noTags).Replace('\u00a0', ' ').Trim();
        }

        private static string? ResolveBindingsText(object mlt)
        {
            if (mlt == null) return null;
            if (mlt is string direct) return CleanBindingsText(direct);
            try
            {
                var items = TryGetPropertyValue(mlt, "Items");
                if (items is IEnumerable en)
                {
                    string? first = null;
                    string? zh = null;
                    foreach (var it in en)
                    {
                        if (it == null) continue;
                        var culture = TryGetPropertyValue(it, "Culture")?.ToString() ?? "";
                        var txt = TryGetPropertyValue(it, "Text") as string;
                        if (string.IsNullOrEmpty(txt)) continue;
                        var plain = CleanBindingsText(txt);
                        if (first == null) first = plain;
                        if (culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) { zh = plain; break; }
                    }
                    if (zh != null || first != null) return zh ?? first;
                }
                var single = TryGetPropertyValue(mlt, "Item") as string;
                if (single != null) return CleanBindingsText(single);
            }
            catch { }
            return mlt.ToString();
        }

        private static JsonNode? ToBindingsJson(object? value, int depth)
        {
            if (value == null) return null;
            var t = value.GetType();
            if (value is string || t.IsPrimitive || t.IsEnum || value is decimal || value is DateTime)
                return ToBindingsJsonScalar(value);
            var tn = t.Name;
            var tfn = t.FullName ?? tn;
            if (tn.IndexOf("MultilingualText", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tfn.IndexOf("MultilingualText", StringComparison.OrdinalIgnoreCase) >= 0)
                return JsonValue.Create(ResolveBindingsText(value));

            if (value is IEnumerable en && !(value is string))
            {
                var arr = new JsonArray();
                int n = 0;
                foreach (var it in en)
                {
                    if (n++ >= 200) break;
                    arr.Add(ToBindingsJson(it, depth + 1));
                }
                return arr;
            }

            if (depth >= 4) return JsonValue.Create(value.ToString());
            var o = new JsonObject();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanRead || p.GetIndexParameters().Length != 0) continue;
                if (p.Name == "Parent" || p.Name == "OwnedBy") continue;
                object? v;
                try { v = p.GetValue(value); } catch { continue; }
                if (v == null) continue;
                var child = ToBindingsJson(v, depth + 1);
                if (child == null) continue;
                if (child is JsonObject jo && jo.Count == 0) continue;
                o[p.Name] = child;
            }
            return o;
        }
    }
}
