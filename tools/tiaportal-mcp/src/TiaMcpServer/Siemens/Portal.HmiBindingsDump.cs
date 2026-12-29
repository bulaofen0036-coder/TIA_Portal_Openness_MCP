using System;
using System.Reflection;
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
        /// All extraction, paging, diagnostics and the output-file write live in the zero-dependency
        /// HmiBindingsDump class so the offline suite can feed it synthetic objects. This method
        /// only resolves the screen, reports the result, and (when outputPath is set) asks
        /// HmiBindingsDump.WriteOutputFile to write the complete JSON to disk.
        ///
        /// meta.success is set only after the whole operation has finished: the export helper sets it
        /// when the write returned normally, the in-memory branch sets it right before returning, and
        /// every catch path sets it back to false. A failed export must never report success=true.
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
                meta["notApplicableCount"] = result.NotApplicable.Count;
                meta["complete"] = result.Complete;
                meta["failed"] = doc["failed"]?.DeepClone();
                meta["truncated"] = doc["truncated"]?.DeepClone();
                meta["notApplicable"] = doc["notApplicable"]?.DeepClone();

                var note = result.Complete
                    ? ""
                    : $" Incomplete: {result.Failed.Count} read failure(s), {result.Truncated.Count} truncation(s) - see failed/truncated for paths and reasons.";
                var notApplicableNote = result.NotApplicable.Count == 0
                    ? ""
                    : $" {result.NotApplicable.Count} event-script field(s) Openness reports as not applicable are listed in notApplicable.";

                if (writing)
                {
                    // Writes the file and, only after a normal return from the write, sets
                    // meta.success = result.Complete. On any exception it sets meta.success = false
                    // and puts the exception in meta.error.
                    var export = HmiBindingsDump.WriteOutputFile(doc, outputPath, meta, result.Complete);
                    if (!export.Ok)
                    {
                        meta["success"] = false;
                        return new ResponseMessage
                        {
                            Message = "DumpUnifiedHmiScreenBindings failed",
                            Meta = meta
                        };
                    }
                    return new ResponseMessage
                    {
                        Message = $"Wrote {result.ReturnedItems} of {result.FilteredItems} filtered items ({result.TotalItems} total) from '{hmiSoftwarePath}:{doc["screenName"]?.ToString()}' to '{export.FullPath}'." + note + notApplicableNote,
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

                // Everything is assembled; this is the last statement before returning.
                meta["success"] = result.Complete;
                return new ResponseMessage { Message = message + note + notApplicableNote, Meta = meta };
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                meta["success"] = false;
                meta["error"] = $"{tie.InnerException.GetType().FullName}: {tie.InnerException.Message}";
                return new ResponseMessage { Message = "DumpUnifiedHmiScreenBindings failed", Meta = meta };
            }
            catch (Exception ex)
            {
                meta["success"] = false;
                meta["error"] = ex.ToString();
                return new ResponseMessage { Message = "DumpUnifiedHmiScreenBindings failed", Meta = meta };
            }
        }
    }
}
