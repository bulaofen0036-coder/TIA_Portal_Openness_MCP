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

namespace TiaMcpServer.ModelContextProtocol
{
    /// <summary>
    /// One thing the dump could not read, or had to cut short. Never dropped silently:
    /// every entry names the JSON path (relative to the response, e.g. items[3].Text) and why.
    /// </summary>
    public sealed class HmiBindingIssue
    {
        public string Path { get; set; } = "";
        public string Property { get; set; } = "";
        public string Reason { get; set; } = "";
        /// <summary>For a truncated collection: its size when the object reports it.</summary>
        public int? Total { get; set; }
        /// <summary>For a truncated collection: how many items were kept.</summary>
        public int? Returned { get; set; }
    }

    /// <summary>Result of one DumpUnifiedHmiScreenBindings call over a Unified screen.</summary>
    public sealed class HmiBindingsDumpResult
    {
        public JsonObject Document { get; set; } = new JsonObject();
        public int TotalItems { get; set; }
        public int FilteredItems { get; set; }
        public int Offset { get; set; }
        public int ReturnedItems { get; set; }
        public bool HasMore { get; set; }
        public int? NextOffset { get; set; }
        public List<HmiBindingIssue> Failed { get; } = new List<HmiBindingIssue>();
        public List<HmiBindingIssue> Truncated { get; } = new List<HmiBindingIssue>();
        /// <summary>Fields Openness itself reports as not applicable (event script ScriptDynamization
        /// DynamizationType/PropertyName). Listed for transparency; they do not affect Complete.</summary>
        public List<HmiBindingIssue> NotApplicable { get; } = new List<HmiBindingIssue>();
        /// <summary>True only when nothing failed and nothing was truncated.</summary>
        public bool Complete => Failed.Count == 0 && Truncated.Count == 0;
    }

    /// <summary>Outcome of writing the complete JSON document to outputPath.</summary>
    public sealed class HmiBindingsExportResult
    {
        public bool Ok { get; set; }
        public string? FullPath { get; set; }
        public int Bytes { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>
    /// Read-only extraction behind DumpUnifiedHmiScreenBindings.
    ///
    /// Zero dependency on Openness / the MCP SDK on purpose: the offline suite feeds synthetic
    /// object graphs to this same code (same reason as HmiDetailRead). Everything that could
    /// stay silent in production is decided here:
    ///  - text cultures are read from MultilingualTextItem.Language.Culture (V20 has no direct
    ///    Culture property on the item) and EVERY language is returned as { "zh-CN": "...", ... };
    ///  - a property getter that throws, an enumeration that breaks off, a collection longer than
    ///    MaxCollectionItems and an object deeper than MaxDepth are reported in Failed/Truncated
    ///    with the JSON path and reason — never skipped with a bare continue/break;
    ///  - the default page is DefaultLimit items with hasMore/nextOffset, so a 263-item screen
    ///    cannot flood the model context; outputAll (used when outputPath is set) still writes
    ///    the complete filtered list.
    /// </summary>
    internal static class HmiBindingsDump
    {
        /// <summary>Default page size. A real screen was measured at 263 items / ~210 KB.</summary>
        public const int DefaultLimit = 50;
        public const int MaxCollectionItems = 200;
        public const int MaxDepth = 4;

        private static readonly string[] ScalarProperties =
        {
            "Visible", "Enabled", "Left", "Top", "Width", "Height", "ProcessValue", "OutputFormat",
            "ResourceList", "SelectedIndex", "IOFieldType", "IsAlternateState", "RequireExplicitUnlock",
            "Authorization", "HotKey", "Hotkey"
        };

        private static readonly string[] TextProperties = { "Text", "AlternateText", "ToolTipText" };

        private static readonly string[] NestedCollections =
        {
            "Dynamizations", "EventHandlers", "PropertyEventHandlers", "PressedStateTags"
        };

        /// <summary>
        /// Builds the JSON document for one screen.
        /// </summary>
        /// <param name="screen">Openness screen object (or a synthetic one in tests).</param>
        /// <param name="offset">Zero-based start in the filtered item list; values below 0 count as 0.</param>
        /// <param name="limit">Maximum items to return; 0 (or less) means all remaining. Ignored when outputAll is true.</param>
        /// <param name="outputAll">True when the caller writes the document to outputPath: the whole filtered
        /// list is emitted regardless of offset/limit, with hasMore=false and nextOffset=null.</param>
        public static HmiBindingsDumpResult Build(
            object screen,
            string hmiSoftwarePath,
            string screenName,
            string? itemTypes = "",
            int offset = 0,
            int limit = DefaultLimit,
            bool outputAll = false)
        {
            if (screen == null) throw new ArgumentNullException(nameof(screen));
            var result = new HmiBindingsDumpResult();

            var rawItems = ReadProperty(screen, "ScreenItems", "screen", result, out _);
            if (rawItems == null || rawItems is string || !(rawItems is IEnumerable rawEnumerable))
                throw new InvalidOperationException($"ScreenItems not found on screen '{screenName}'.");

            var all = new List<object>();
            try
            {
                foreach (var it in rawEnumerable)
                    if (it != null) all.Add(it);
            }
            catch (Exception ex)
            {
                Fail(result, "screen.ScreenItems", "ScreenItems",
                    "enumeration stopped after " + all.Count + " item(s): " + Describe(ex));
            }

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

            var count = filtered.Count;
            int off;
            int take;
            bool hasMore;
            int? next;
            if (outputAll)
            {
                // outputPath writes the complete filtered result; paging parameters do not shrink it.
                off = 0;
                take = count;
                hasMore = false;
                next = null;
            }
            else
            {
                off = Math.Max(0, offset);
                if (off > count) off = count;
                take = limit > 0 ? Math.Min(limit, count - off) : count - off;
                hasMore = off + take < count;
                next = hasMore ? off + take : (int?)null;
            }

            var itemsArr = new JsonArray();
            for (int i = 0; i < take; i++)
                itemsArr.Add(BuildItem(filtered[off + i], "items[" + i + "]", result));

            var nameVal = ReadProperty(screen, "Name", "screen", result, out _);
            var screenNameActual = nameVal?.ToString();
            if (string.IsNullOrEmpty(screenNameActual)) screenNameActual = screenName;
            var widthVal = ReadProperty(screen, "Width", "screen", result, out _);
            var heightVal = ReadProperty(screen, "Height", "screen", result, out _);

            JsonNode? nextNode = next.HasValue ? JsonValue.Create(next.Value) : null;
            var doc = new JsonObject
            {
                ["hmiSoftwarePath"] = hmiSoftwarePath ?? "",
                ["screenName"] = screenNameActual,
                ["screenType"] = screen.GetType().Name,
                ["width"] = ToScalar(widthVal),
                ["height"] = ToScalar(heightVal),
                ["totalItems"] = all.Count,
                ["filteredItems"] = count,
                ["offset"] = off,
                ["returnedItems"] = itemsArr.Count,
                ["hasMore"] = hasMore,
                ["nextOffset"] = nextNode,
                ["itemTypes"] = string.Join(",", filters.ToArray()),
                ["failed"] = IssuesJson(result.Failed),
                ["failedCount"] = result.Failed.Count,
                ["truncated"] = IssuesJson(result.Truncated),
                ["truncatedCount"] = result.Truncated.Count,
                ["notApplicable"] = IssuesJson(result.NotApplicable),
                ["notApplicableCount"] = result.NotApplicable.Count,
                ["items"] = itemsArr
            };

            result.Document = doc;
            result.TotalItems = all.Count;
            result.FilteredItems = count;
            result.Offset = off;
            result.ReturnedItems = itemsArr.Count;
            result.HasMore = hasMore;
            result.NextOffset = next;
            return result;
        }

        /// <summary>
        /// Writes the complete JSON document to outputPath. meta.success is set ONLY here, after the
        /// whole write has finished: a failed write (for example outputPath points at an existing
        /// directory) leaves meta.success=false and puts the exception in meta.error. A successful
        /// write records meta.success=dataComplete, because an incomplete dump must still not look
        /// successful. Nothing is recorded as written unless File.WriteAllText returned normally.
        /// </summary>
        public static HmiBindingsExportResult WriteOutputFile(JsonObject document, string outputPath, JsonObject meta, bool dataComplete)
        {
            var output = new HmiBindingsExportResult();
            try
            {
                var fullPath = Path.GetFullPath(outputPath);
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var json = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(fullPath, json, new UTF8Encoding(false));
                output.Ok = true;
                output.FullPath = fullPath;
                output.Bytes = Encoding.UTF8.GetByteCount(json);
                meta["outputPath"] = fullPath;
                meta["bytes"] = output.Bytes;
                meta["success"] = dataComplete;
            }
            catch (Exception ex)
            {
                output.Ok = false;
                output.Error = ex.ToString();
                meta.Remove("outputPath");
                meta.Remove("bytes");
                meta["error"] = output.Error;
                meta["success"] = false;
            }
            return output;
        }

        private static JsonObject BuildItem(object item, string itemPath, HmiBindingsDumpResult diag)
        {
            var o = new JsonObject();
            var t = item.GetType();

            var nameVal = ReadProperty(item, "Name", itemPath, diag, out var nameErr);
            o["name"] = nameErr != null ? "" : (nameVal?.ToString() ?? "");
            o["type"] = t.Name;
            o["typeFullName"] = t.FullName ?? t.Name;

            foreach (var prop in ScalarProperties)
            {
                var v = ReadProperty(item, prop, itemPath, diag, out var error);
                if (error != null)
                {
                    o[prop] = "<read error: " + error.GetType().Name + ">";
                    continue;
                }
                if (v != null) o[prop] = ToScalar(v);
            }

            foreach (var prop in TextProperties)
            {
                var mlt = ReadProperty(item, prop, itemPath, diag, out var error);
                if (error != null || mlt == null) continue;
                var txt = ResolveText(mlt, itemPath + "." + prop, prop, diag);
                if (txt != null) o[prop] = txt;
            }

            var ib = ReadProperty(item, "InputBehavior", itemPath, diag, out var ibErr);
            if (ibErr == null && ib != null)
            {
                var j = ToJson(ib, 0, itemPath + ".InputBehavior", "InputBehavior", diag);
                if (j is JsonObject jo && jo.Count > 0) o["InputBehavior"] = jo;
            }

            foreach (var coll in NestedCollections)
            {
                var c = ReadProperty(item, coll, itemPath, diag, out var error);
                if (error != null || c == null || c is string || !(c is IEnumerable enumerable)) continue;
                var arr = new JsonArray();
                try
                {
                    foreach (var sub in enumerable)
                    {
                        if (sub == null) continue;
                        arr.Add(ToJson(sub, 0, itemPath + "." + coll + "[" + arr.Count + "]", coll, diag));
                    }
                }
                catch (Exception ex)
                {
                    Fail(diag, itemPath + "." + coll, coll,
                        "enumeration stopped after " + arr.Count + " item(s): " + Describe(ex));
                }
                if (arr.Count > 0) o[coll] = arr;
            }
            return o;
        }

        private static JsonNode? ToScalar(object? v)
        {
            if (v == null) return null;
            if (v is string s) return JsonValue.Create(s);
            if (v is bool b) return JsonValue.Create(b);
            if (v is ulong ul)
                return ul <= long.MaxValue ? JsonValue.Create((long)ul) : JsonValue.Create(ul.ToString());
            if (v is byte || v is sbyte || v is short || v is ushort || v is int || v is uint || v is long)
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

        /// <summary>
        /// Resolves a text value. A plain string stays a string; a MultilingualText becomes an
        /// object keyed by every language it carries, e.g. {"zh-CN":"启动","en-US":"Start"}.
        ///
        /// V20's MultilingualTextItem has no direct Culture property: the tag lives at
        /// Language.Culture (same fact as #75). A direct row.Culture is still honoured as a
        /// fallback for older/synthetic objects. Returning only the first item, or only one
        /// language, is exactly the bug this replaces.
        /// </summary>
        private static JsonNode? ResolveText(object? mlt, string path, string property, HmiBindingsDumpResult diag)
        {
            if (mlt == null) return null;
            if (mlt is string direct)
            {
                var cleanedDirect = CleanBindingsText(direct);
                return cleanedDirect.Length == 0 ? null : JsonValue.Create(cleanedDirect);
            }

            var itemsObj = ReadProperty(mlt, "Items", path, diag, out _);
            if (itemsObj is IEnumerable en && !(itemsObj is string))
            {
                var map = new JsonObject();
                int i = 0;
                try
                {
                    foreach (var it in en)
                    {
                        var rowPath = path + ".Items[" + i + "]";
                        i++;
                        if (it == null) continue;
                        if (it is string plainRow)
                        {
                            if (!map.ContainsKey("und")) map["und"] = CleanBindingsText(plainRow);
                            continue;
                        }

                        string? culture = null;
                        var language = ReadProperty(it, "Language", rowPath, diag, out _);
                        if (language != null)
                        {
                            var c = ReadProperty(language, "Culture", rowPath + ".Language", diag, out _);
                            if (c != null) culture = c.ToString();
                        }
                        if (string.IsNullOrEmpty(culture))
                        {
                            // Fallback only: V20 rows do not expose Culture directly.
                            var c = ReadProperty(it, "Culture", rowPath, diag, out _);
                            if (c != null) culture = c.ToString();
                        }
                        if (string.IsNullOrEmpty(culture)) culture = "und";

                        var textVal = ReadProperty(it, "Text", rowPath, diag, out _);
                        var plain = CleanBindingsText(textVal as string ?? textVal?.ToString());
                        if (!map.ContainsKey(culture!)) map[culture!] = plain;
                    }
                }
                catch (Exception ex)
                {
                    Fail(diag, path + ".Items", "Items",
                        "enumeration stopped after " + i + " item(s): " + Describe(ex));
                }
                if (map.Count > 0) return map;
            }

            var single = ReadProperty(mlt, "Item", path, diag, out _) as string;
            if (single != null)
            {
                var cleanedSingle = CleanBindingsText(single);
                return cleanedSingle.Length == 0 ? null : JsonValue.Create(cleanedSingle);
            }
            return null;
        }

        private static JsonNode? ToJson(object? value, int depth, string path, string property, HmiBindingsDumpResult diag)
        {
            if (value == null) return null;
            var t = value.GetType();
            if (value is string || t.IsPrimitive || t.IsEnum || value is decimal || value is DateTime)
                return ToScalar(value);

            var tn = t.Name;
            var tfn = t.FullName ?? tn;
            if (tn.IndexOf("MultilingualText", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tfn.IndexOf("MultilingualText", StringComparison.OrdinalIgnoreCase) >= 0)
                return ResolveText(value, path, property, diag);

            if (value is IEnumerable en)
            {
                var arr = new JsonArray();
                int n = 0;
                try
                {
                    foreach (var it in en)
                    {
                        if (n >= MaxCollectionItems)
                        {
                            int? total = CollectionCount(value);
                            Truncate(diag, path, property,
                                total.HasValue
                                    ? $"collection has {total.Value} items; only the first {MaxCollectionItems} are included"
                                    : $"collection has more than {MaxCollectionItems} items; only the first {MaxCollectionItems} are included",
                                total, MaxCollectionItems);
                            break;
                        }
                        arr.Add(ToJson(it, depth + 1, path + "[" + n + "]", property, diag));
                        n++;
                    }
                }
                catch (Exception ex)
                {
                    Fail(diag, path, property, "enumeration stopped after " + n + " item(s): " + Describe(ex));
                }
                return arr;
            }

            if (depth >= MaxDepth)
            {
                string text;
                try
                {
                    text = value.ToString() ?? "";
                }
                catch (Exception ex)
                {
                    Fail(diag, path, property, "ToString failed at depth limit " + MaxDepth + ": " + Describe(ex));
                    return null;
                }
                Truncate(diag, path, property,
                    $"depth limit {MaxDepth} reached; value returned as text ({tn}) instead of being expanded");
                return JsonValue.Create(text);
            }

            var o = new JsonObject();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanRead || p.GetIndexParameters().Length != 0) continue;
                if (p.Name == "Parent" || p.Name == "OwnedBy") continue;
                object? v;
                try
                {
                    v = p.GetValue(value);
                }
                catch (Exception ex)
                {
                    var propPath = path + "." + p.Name;
                    if (IsInapplicableEventScriptField(value.GetType(), p.Name, ex))
                    {
                        // V20/V21 ScriptDynamization: Openness itself says these two fields are not
                        // supported for an event script action. The script body is still readable;
                        // keep the fact visible in its own list without calling it a read failure.
                        diag.NotApplicable.Add(new HmiBindingIssue
                        {
                            Path = propPath,
                            Property = p.Name,
                            Reason = "Openness reports this field as not supported for an event script action; not applicable, not a read failure."
                        });
                        continue;
                    }
                    Fail(diag, propPath, p.Name, Describe(ex));
                    continue;
                }
                if (v == null) continue;
                var child = ToJson(v, depth + 1, path + "." + p.Name, p.Name, diag);
                if (child == null) continue;
                if (child is JsonObject jo && jo.Count == 0) continue;
                o[p.Name] = child;
            }
            return o;
        }

        private static int? CollectionCount(object collection)
        {
            try
            {
                if (collection is ICollection col) return col.Count;
                var countProp = collection.GetType().GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
                if (countProp != null && countProp.PropertyType == typeof(int) && countProp.GetIndexParameters().Length == 0)
                    return (int?)countProp.GetValue(collection);
            }
            catch
            {
                // The count is optional context; the truncation itself is already recorded.
            }
            return null;
        }

        /// <summary>
        /// Reads one public instance property. A missing property is not an error (Openness item
        /// types differ); a getter that throws IS one: it is recorded in Failed with its path and
        /// the unwrapped exception, and error is returned to the caller for an inline placeholder.
        /// </summary>
        private static object? ReadProperty(object target, string name, string path, HmiBindingsDumpResult diag, out Exception? error)
        {
            error = null;
            var failPath = string.IsNullOrEmpty(path) ? name : path + "." + name;
            PropertyInfo? prop;
            try
            {
                prop = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            }
            catch (Exception ex)
            {
                error = Unwrap(ex);
                Fail(diag, failPath, name, Describe(error));
                return null;
            }
            if (prop == null || !prop.CanRead || prop.GetIndexParameters().Length != 0) return null;
            try
            {
                return prop.GetValue(target);
            }
            catch (Exception ex)
            {
                error = Unwrap(ex);
                Fail(diag, failPath, name, Describe(error));
                return null;
            }
        }

        private static Exception Unwrap(Exception ex)
        {
            return ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
        }

        private static string Describe(Exception ex)
        {
            var inner = Unwrap(ex);
            return inner.GetType().Name + ": " + inner.Message;
        }

        /// <summary>
        /// True only for the one known non-error: Openness's ScriptDynamization for an event script
        /// action throws on DynamizationType / PropertyName with a message saying the field is not
        /// supported for an event script action (seen on V20 and V21). The script body itself is
        /// readable. All three must hold: property name, runtime type ScriptDynamization, and that
        /// exact explanation in the exception chain. A different exception message, another type,
        /// or any other field is still a real read failure and still makes the dump incomplete.
        /// </summary>
        private static bool IsInapplicableEventScriptField(Type type, string property, Exception ex)
        {
            if (!string.Equals(property, "DynamizationType", StringComparison.Ordinal)
                && !string.Equals(property, "PropertyName", StringComparison.Ordinal))
                return false;

            var name = type.Name ?? "";
            var full = type.FullName ?? name;
            var isScriptDynamization = string.Equals(name, "ScriptDynamization", StringComparison.Ordinal)
                || full.EndsWith(".Script.ScriptDynamization", StringComparison.Ordinal);
            if (!isScriptDynamization) return false;

            return ExceptionMessages(ex).IndexOf("not supported for event script action", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExceptionMessages(Exception ex)
        {
            var sb = new StringBuilder();
            for (var e = ex; e != null; e = e.InnerException)
                sb.Append(' ').Append(e.Message);
            return sb.ToString();
        }

        private static void Fail(HmiBindingsDumpResult diag, string path, string property, string reason)
        {
            diag.Failed.Add(new HmiBindingIssue { Path = path, Property = property, Reason = reason });
        }

        private static void Truncate(HmiBindingsDumpResult diag, string path, string property, string reason,
            int? total = null, int? returned = null)
        {
            diag.Truncated.Add(new HmiBindingIssue
            {
                Path = path,
                Property = property,
                Reason = reason,
                Total = total,
                Returned = returned
            });
        }

        private static JsonArray IssuesJson(IEnumerable<HmiBindingIssue> issues)
        {
            var arr = new JsonArray();
            foreach (var i in issues)
            {
                var o = new JsonObject
                {
                    ["path"] = i.Path,
                    ["property"] = i.Property,
                    ["reason"] = i.Reason
                };
                if (i.Total.HasValue) o["total"] = i.Total.Value;
                if (i.Returned.HasValue) o["returned"] = i.Returned.Value;
                arr.Add(o);
            }
            return arr;
        }
    }
}
