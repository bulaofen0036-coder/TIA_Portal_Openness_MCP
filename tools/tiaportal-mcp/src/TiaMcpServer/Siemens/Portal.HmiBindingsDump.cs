using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TiaMcpServer.ModelContextProtocol;

namespace TiaMcpServer.Siemens
{
    public partial class Portal
    {
        /// <summary>
        /// Read-only dump of Unified screen items including nested bindings/scripts.
        /// Added as an in-process MCP tool so external helper EXEs are not needed (and no extra TIA Openness whitelist entry).
        ///
        /// All extraction, paging and diagnostics live in the zero-dependency HmiBindingsDump class so
        /// the offline suite can feed it synthetic objects. This method only resolves the screen,
        /// reports the result, and (when outputPath is set) writes the complete JSON to disk.
        /// </summary>
        public ResponseMessage DumpUnifiedHmiScreenBindings(string hmiSoftwarePath, string screenName, string itemTypes = "", int offset = 0, int limit = HmiBindingsDump.DefaultLimit, string outputPath = "")
        {
            var meta = new JsonObject
            {
                ["timestamp"] = DateTime.Now,
                ["tool"] = "DumpUnifiedHmiScreenBindings",
                ["success"] = false
            };

            try
            {
                if (IsProjectNull())
                    throw new InvalidOperationException("No project is open. Attach or open the project first.");

                var sw = ResolveHmiSoftwareOrThrow(hmiSoftwarePath);
                var screen = TryFindScreenByName(sw, screenName);
                if (screen == null)
                    throw new InvalidOperationException($"HMI screen not found: '{screenName}' in '{hmiSoftwarePath}'.");

                var writing = !string.IsNullOrWhiteSpace(outputPath);
                var result = HmiBindingsDump.Build(screen, hmiSoftwarePath, screenName, itemTypes, offset, limit, outputAll: writing);
                var doc = result.Document;

                meta["totalItems"] = result.TotalItems;
                meta["filteredItems"] = result.FilteredItems;
                meta["offset"] = result.Offset;
                meta["returnedItems"] = result.ReturnedItems;
                meta["hasMore"] = result.HasMore;
                meta["nextOffset"] = result.NextOffset.HasValue ? JsonValue.Create(result.NextOffset.Value) : null;
                meta["failedCount"] = result.Failed.Count;
                meta["truncatedCount"] = result.Truncated.Count;
                meta["complete"] = result.Complete;
                meta["failed"] = doc["failed"]?.DeepClone();
                meta["truncated"] = doc["truncated"]?.DeepClone();
                meta["success"] = result.Complete;

                var note = result.Complete
                    ? ""
                    : $" Incomplete: {result.Failed.Count} read failure(s), {result.Truncated.Count} truncation(s) - see failed/truncated for paths and reasons.";

                if (writing)
                {
                    var fullPath = Path.GetFullPath(outputPath);
                    var dir = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var json = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(fullPath, json, new UTF8Encoding(false));
                    meta["outputPath"] = fullPath;
                    meta["bytes"] = Encoding.UTF8.GetByteCount(json);
                    return new ResponseMessage
                    {
                        Message = $"Wrote {result.ReturnedItems} of {result.FilteredItems} filtered items ({result.TotalItems} total) from '{hmiSoftwarePath}:{doc["screenName"]?.ToString()}' to '{fullPath}'." + note,
                        Meta = meta
                    };
                }

                meta["screen"] = new JsonObject
                {
                    ["hmiSoftwarePath"] = hmiSoftwarePath,
                    ["screenName"] = doc["screenName"]?.DeepClone(),
                    ["screenType"] = doc["screenType"]?.DeepClone(),
                    ["width"] = doc["width"]?.DeepClone(),
                    ["height"] = doc["height"]?.DeepClone(),
                    ["totalItems"] = result.TotalItems,
                    ["filteredItems"] = result.FilteredItems
                };
                meta["items"] = doc["items"]?.DeepClone();

                var range = result.ReturnedItems == 0
                    ? "none"
                    : $"{result.Offset}..{result.Offset + result.ReturnedItems - 1}";
                var message = $"Read items [{range}] of {result.FilteredItems} filtered ({result.TotalItems} total) from '{hmiSoftwarePath}:{doc["screenName"]?.ToString()}'.";
                if (result.HasMore) message += $" More items available: hasMore=true, nextOffset={result.NextOffset}.";
                return new ResponseMessage { Message = message + note, Meta = meta };
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                meta["error"] = $"{tie.InnerException.GetType().FullName}: {tie.InnerException.Message}";
                return new ResponseMessage { Message = "DumpUnifiedHmiScreenBindings failed", Meta = meta };
            }
            catch (Exception ex)
            {
                meta["error"] = ex.ToString();
                return new ResponseMessage { Message = "DumpUnifiedHmiScreenBindings failed", Meta = meta };
            }
        }
    }
}
