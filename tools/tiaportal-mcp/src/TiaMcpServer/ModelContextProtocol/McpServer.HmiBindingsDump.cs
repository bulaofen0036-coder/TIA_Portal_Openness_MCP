using System;
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace TiaMcpServer.ModelContextProtocol
{
    public static partial class McpServer
    {
        [McpServerTool(Name = "DumpUnifiedHmiScreenBindings"), Description("[L2][HMI-Unified][READ-ONLY] Dump Unified HMI screen items with text, scalar properties, InputBehavior, Dynamizations (including TagDynamization tag names), EventHandlers (including ScriptCode), PropertyEventHandlers and PressedStateTags. Text values are returned per language, e.g. Text: {\"zh-CN\":\"...\",\"en-US\":\"...\"} (read from MultilingualTextItem.Language.Culture). Solves the gap where GetHmiScreenItemDetails only returns simple attributes and GetObjectProperty cannot enumerate nested dynamization/event objects. Paged by default: limit defaults to 50 and the result carries hasMore/nextOffset. Items are filtered with itemTypes (e.g. 'HmiButton,HmiIOField'). Real read failures, broken enumerations and truncations (collections over 200 items, objects deeper than 4 levels) are listed in failed/truncated with path and reason; complete is false then. Fields Openness itself reports as not supported for an event script action (ScriptDynamization.DynamizationType / PropertyName; the script body is still read) are listed separately in notApplicable and do not affect complete. outputPath writes the complete filtered JSON (all items, paging ignored) to a local file and returns a summary; when that write fails, success is false with the error in meta.error. Requires Connect/AttachToOpenProject.")]
        public static ResponseMessage DumpUnifiedHmiScreenBindings(
            [Description("hmiSoftwarePath: HMI software path, e.g. 'HMI_RT_2'")] string hmiSoftwarePath,
            [Description("screenName: target Unified screen name, e.g. 'Main'")] string screenName,
            [Description("itemTypes: optional comma-separated short or full type names; e.g. 'HmiButton,HmiIOField,HmiToggleSwitch,HmiSymbolicIOField'; empty means all items")] string itemTypes = "",
            [Description("offset: zero-based start index in the filtered item list; default 0. Ignored when outputPath is set")] int offset = 0,
            [Description("limit: maximum items to return; default 50; 0 means all remaining. Ignored when outputPath is set (the whole filtered result is written to the file)")] int limit = HmiBindingsDump.DefaultLimit,
            [Description("outputPath: optional local JSON file path. When set, ALL filtered items are written there (offset/limit are ignored) and the response contains only a summary")] string outputPath = "")
        {
            try
            {
                return Portal.DumpUnifiedHmiScreenBindings(hmiSoftwarePath, screenName, itemTypes, offset, limit, outputPath);
            }
            catch (Exception ex) when (!(ex is McpException))
            {
                throw new McpException($"Unexpected error dumping HMI bindings for screen '{screenName}': {ex.Message}", ex, McpErrorCode.InternalError);
            }
        }
    }
}
